// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Yoji

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Upipe.Editor
{
    // `script eval`: compiles the snippet with the Roslyn compiler that ships with the Editor (the one Unity
    // compiles project scripts with) in a separate process, loads the assembly from memory and runs it on the
    // main thread. Compiling happens on the HTTP thread, so the main thread only pays for running the script.
    internal static class ScriptEvalCommand
    {
        const int MaxResultDepth = 4;
        const int MaxResultItems = 1000;
        const int MaxResultNodes = 10000;
        const int MaxVoidHashes = 64;
        const string EvalNoWarn = "1998,0162,0105";

        static readonly object s_VoidLock = new object();
        static readonly HashSet<string> s_VoidTrailingHashes = new HashSet<string>(StringComparer.Ordinal);
        static readonly Queue<string> s_VoidOrder = new Queue<string>();

        internal static void Detach()
        {
            lock (s_VoidLock)
            {
                s_VoidTrailingHashes.Clear();
                s_VoidOrder.Clear();
            }
        }

        // Called on the main thread while the server starts.
        public static void Register()
        {
            CscCompiler.Initialize();

            CommandRegistry.Register(new CommandEntry
            {
                Group = "script",
                Name = "eval",
                Alias = "eval",
                Description = "Compile and run C#: statements, using directives, local functions and types, await. " +
                    "The value of `return x;` or of a trailing expression is the result.",
                Tags = new[] { "scripts" },
                Parameters = new[]
                {
                    new CommandParameter { Name = "code", Description = "C# code to evaluate. Give either code or file." },
                    new CommandParameter { Name = "file", Description = "Path to a .cs file to evaluate instead, relative to the project root." },
                    new CommandParameter { Name = "timeout", IsInteger = true, Description = "Timeout in seconds for the whole run (default 30); 1000 or more is read as milliseconds." },
                    new CommandParameter { Name = "dry-run", IsBool = true, Description = "Compile only and report diagnostics." },
                    // Last, so positional binding of the parameters above stays as it was.
                    new CommandParameter { Name = "timeout-ms", IsInteger = true, Description = "Timeout in milliseconds; used instead of timeout when both are given." },
                },
                MainThreadRequired = false,
                WaitsForSettle = true,
                DefaultTimeoutSeconds = 30,
                TimeoutIsMillisecondsFrom = 1000, // the unity CLI's skill docs write `eval --timeout 15000`
                CancellableHandler = Eval,
            });
        }

        // `timedOut` is cancelled when the request times out: work that has not started is skipped and this
        // HTTP thread stops waiting, while a script already running keeps going on the main thread, as the docs say.
        static object Eval(JObject parameters, CommandContext context)
        {
            var timedOut = context.Cancel;
            var code = (string)parameters["code"];
            var file = (string)parameters["file"];
            var dryRun = CommandRegistry.ReadBool(parameters, "dry-run", false);
            if (code != null && file != null)
                throw CommandFailure.InvalidUsage("Give either the code or --file, not both.");
            if (code == null && file == null)
                throw CommandFailure.InvalidUsage("Give the code to evaluate, or --file with a path to a .cs file");
            if (file != null)
                code = File.ReadAllText(ResolveScriptPath(file));
            if (string.IsNullOrWhiteSpace(code))
                throw CommandFailure.InvalidUsage("The code to evaluate is empty.");

            var namespaceName = "UpipeEval_" + CscCompiler.ShortHash(code);
            var (assembly, symbols) = CompileScript(code, namespaceName, timedOut);
            if (dryRun)
                return null;
            timedOut.ThrowIfCancellationRequested();

            var script = (Task<object>)MainThreadQueue.RunAndWait(
                () => Start(assembly, symbols, namespaceName + "." + EvalSource.ClassName), timedOut, "EVAL_INTERNAL_ERROR: could not start the script");
            return Await(script, timedOut, "EVAL_INTERNAL_ERROR");
        }

        // Waits for a started script (eval or script run) and converts its value. From here on a domain reload must
        // not read as the retryable 503: the script has started, and a client that resends would run it again from the top.
        internal static object Await(Task<object> script, CancellationToken cancel, string internalError)
        {
            try
            {
                // Blocks this thread only; the script's awaits resume where their awaitable resumes them.
                script.Wait(cancel);
            }
            catch (Exception e) when (MainThreadQueue.DomainReloadInProgress && UpipeServer.Unwrap(e) is OperationCanceledException)
            {
                throw new CommandFailure("Command Execution Failed",
                    "The script started, but a domain reload cut it off; check what it did before running it again.");
            }
            catch (AggregateException e)
            {
                var error = UpipeServer.Unwrap(e);
                if (error is OperationCanceledException && cancel.IsCancellationRequested)
                    throw error;
                // Eval frames read "in script:LINE" rather than the temporary file's full path.
                var trace = (error.StackTrace ?? "").Replace(CscCompiler.WorkDirectory + Path.DirectorySeparatorChar, "");
                throw new CommandFailure("Command Execution Failed",
                    $"RUNTIME_EXCEPTION: Runtime Error. {error.GetType().Name}: {error.Message}\n{trace}");
            }
            var value = script.Result;
            try
            {
                // Reading a Unity object (even its name) is main-thread only.
                return MainThreadQueue.RunAndWait(() => ToJson(value), cancel, internalError + ": could not convert the result");
            }
            catch (Exception e) when (e is EditorReloadingException || (MainThreadQueue.DomainReloadInProgress && e is OperationCanceledException))
            {
                throw new CommandFailure("Command Execution Failed",
                    "The script ran, but a domain reload started before its result could be read.");
            }
        }

        // A trailing expression is returned as the result; when it turns out to be a void call (Debug.Log("x")),
        // compile it again as a plain statement, which returns null, and remember its hash so repeats hit cache directly.
        static (byte[] assembly, byte[] symbols) CompileScript(string code, string namespaceName, CancellationToken cancel)
        {
            var codeHash = CscCompiler.ShortHash(code);
            bool knownVoid;
            lock (s_VoidLock)
                knownVoid = s_VoidTrailingHashes.Contains(codeHash);
            if (knownVoid)
                return Compile(namespaceName, EvalSource.Build(code, namespaceName, wrapTrailing: false), cancel);

            if (EvalSource.HasTrailingExpression(code))
            {
                var statementSource = EvalSource.Build(code, namespaceName, wrapTrailing: false);
                if (CscCompiler.TryCompileFromCache(namespaceName, statementSource, EvalNoWarn, CscCompiler.EditorDefines, out var cachedAsm, out var cachedPdb))
                {
                    RememberVoidHash(codeHash);
                    return (cachedAsm, cachedPdb);
                }
            }

            try
            {
                return Compile(namespaceName, EvalSource.Build(code, namespaceName), cancel);
            }
            catch (CommandFailure failure) when (failure.Message.Contains("error CS0030: Cannot convert type 'void' to 'object'") &&
                                                 EvalSource.HasTrailingExpression(code))
            {
                RememberVoidHash(codeHash);
                return Compile(namespaceName, EvalSource.Build(code, namespaceName, wrapTrailing: false), cancel);
            }
        }

        static void RememberVoidHash(string codeHash)
        {
            lock (s_VoidLock)
            {
                if (s_VoidTrailingHashes.Add(codeHash))
                {
                    s_VoidOrder.Enqueue(codeHash);
                    while (s_VoidOrder.Count > MaxVoidHashes)
                        s_VoidTrailingHashes.Remove(s_VoidOrder.Dequeue());
                }
            }
        }

        // Absolute, or relative to the project root; also used by script run (`option` names the flag in errors).
        internal static string ResolveScriptPath(string file, string option = "--file")
        {
            var path = UpipeServer.ResolveProjectPath(file);
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                throw CommandFailure.InvalidUsage(option + " must name a .cs file: " + path);
            if (!File.Exists(path))
                throw CommandFailure.InvalidUsage("File not found: " + path);
            return path;
        }

        static object Start(byte[] assembly, byte[] symbols, string typeName)
        {
            var loaded = symbols != null ? Assembly.Load(assembly, symbols) : Assembly.Load(assembly);
            return loaded.GetType(typeName).GetMethod("Run").Invoke(null, null);
        }

        static (byte[] assembly, byte[] symbols) Compile(string name, string source, CancellationToken cancel)
        {
            // async method without await, the unreachable `return null` after a script's own return, duplicate usings
            var (assembly, symbols, errors) = CscCompiler.Compile(name, source, EvalNoWarn, CscCompiler.EditorDefines, cancel);
            if (errors.Count == 0)
                return (assembly, symbols);
            // Errors in the user's lines read as the official package prints them (1-based line, 0-based column);
            // csc prints the #line file relative to its own folder. Errors in the generated wrapper stay raw.
            var lines = errors.Select(e => Path.GetFileName(e.File) == EvalSource.ScriptFileName ? e.LineColumnText : e.Raw).ToList();
            throw new CommandFailure("Command Execution Failed",
                $"COMPILATION_ERROR: Compilation Failed: {lines.Count} error(s)\n" + string.Join("\n", lines));
        }

        // Caps the total work of converting one result; past it values read as their ToString().
        sealed class Budget
        {
            public int Remaining = MaxResultNodes;
        }

        internal static object ToJson(object value) => ToJson(value, 0, new Budget());

        // The script's value as JSON. Unity objects and Unity value types read as their ToString(), as the
        // official package returns them. Collections become arrays and objects, and other objects are read
        // through their public fields and properties. Framework types (System.*: Task, Lazy, Type, Stream...)
        // are never read that way: their getters can block the main thread (Task.Result) or explode in size.
        // Depth, items per collection and total nodes are capped, so no value can recurse or run forever.
        static object ToJson(object value, int depth, Budget budget)
        {
            if (value == null)
                return null;
            if (value is UnityEngine.Object unityObject)
                return unityObject == null ? null : unityObject.ToString(); // a destroyed object compares equal to null
            if (value is JToken token)
                return token.DeepClone();
            var type = value.GetType();
            if (value is string || value is bool || value is decimal || type.IsPrimitive)
                return JToken.FromObject(value);
            if (type.IsEnum || depth >= MaxResultDepth || --budget.Remaining <= 0 || IsUnityType(type))
                return value.ToString();
            if (value is IDictionary dictionary)
            {
                var map = new JObject();
                foreach (var pair in dictionary.Cast<DictionaryEntry>().Take(MaxResultItems))
                    map[pair.Key?.ToString() ?? ""] = Token(ToJson(pair.Value, depth + 1, budget));
                return map;
            }
            if (value is IEnumerable items)
                return new JArray(items.Cast<object>().Take(MaxResultItems).Select(item => Token(ToJson(item, depth + 1, budget))));
            if (IsFrameworkType(type))
                return value.ToString();

            var result = new JObject();
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                result[field.Name] = Token(ToJson(field.GetValue(value), depth + 1, budget));
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0 || !property.CanRead)
                    continue;
                object member;
                try
                {
                    member = property.GetValue(value);
                }
                catch (Exception)
                {
                    continue; // a getter that throws is left out
                }
                result[property.Name] = Token(ToJson(member, depth + 1, budget));
            }
            return result;
        }

        static JToken Token(object converted) => converted as JToken ?? (converted == null ? JValue.CreateNull() : new JValue(converted));

        static bool IsUnityType(Type type)
        {
            var ns = type.Namespace ?? "";
            return ns.StartsWith("UnityEngine", StringComparison.Ordinal) || ns.StartsWith("UnityEditor", StringComparison.Ordinal);
        }

        // Anonymous types have no namespace and stay readable.
        static bool IsFrameworkType(Type type)
        {
            var ns = type.Namespace ?? "";
            return ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.", StringComparison.Ordinal);
        }
    }
}
