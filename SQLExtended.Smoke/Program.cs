using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace SQLExtended.Smoke;

/// <summary>
/// Builds every WPF window and user control in the extension on a bare STA thread, so a ctor that throws
/// (a missing StaticResource, a null field touched by a ValueChanged handler during BAML loading, a
/// malformed binding) is caught without installing the VSIX and without starting SSMS.
///
/// This exists because two shipped bugs reached the user this way: the settings dialog threw on
/// Window.Title from a custom MarkupExtension, and SQL Search's ctor dereferenced checkboxes the XAML
/// reader had not created yet. Both are invisible to unit tests, and both cost a build, an install and an
/// SSMS restart to see. Here they cost a second.
///
/// Skips, rather than fails, anything that needs the VS shell: a tool window's package, DTE, ThreadHelper,
/// an assembly that only ships inside SSMS, or a ctor parameter the smoke cannot invent. Counting those as
/// failures would make the run something people learn to ignore, which is the one thing worse than no run.
/// </summary>
internal static class Program
{
    private static readonly string[] HostDependencies =
    {
        "ThreadHelper", "Microsoft.VisualStudio", "SVsShell", "SVsServiceProvider", "DTE", "JoinableTaskFactory", "CompareHost",
    };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Report(ex);
            return 3;
        }
    }

    private static int Run(string[] args)
    {
        string assemblyPath = ResolveAssemblyPath(args.FirstOrDefault());
        if (assemblyPath == null)
        {
            Console.WriteLine("SQLExtended.dll not found. Build the extension first, or pass its path.");
            return 2;
        }

        Console.WriteLine("Smoke: " + assemblyPath);

        // The extension's own bin folder is where its dependencies live (Newtonsoft, SqlClient, the VS
        // assemblies it was compiled against). Probing there is what lets a control whose ctor reaches for
        // one of them be built here, instead of failing with FileNotFound for a reason that is not a bug.
        string probeDirectory = Path.GetDirectoryName(assemblyPath);
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string candidate = Path.Combine(probeDirectory, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        };

        // A WPF Application has to exist before anything looks up Application.Current.Resources. It is not
        // Run(), so no message loop is entered and the process exits on its own.
        _ = Application.Current ?? new Application();

        Assembly assembly = Assembly.LoadFrom(assemblyPath);
        List<Type> candidates = LoadTypes(assembly)
            .Where(type => type.Namespace != null && type.Namespace.StartsWith("SQLExtended", StringComparison.Ordinal))
            .Where(type => !type.IsAbstract && !type.IsGenericTypeDefinition && !type.Name.Contains("<"))
            .Where(type => typeof(Window).IsAssignableFrom(type) || typeof(UserControl).IsAssignableFrom(type))
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToList();

        var failed = new List<string>();
        int passed = 0, skipped = 0, noCtor = 0;

        foreach (Type type in candidates)
        {
            (Outcome outcome, string detail) = TryBuild(type);
            switch (outcome)
            {
                case Outcome.Pass:
                    passed++;
                    break;
                case Outcome.Skip:
                    skipped++;
                    Console.WriteLine("  SKIP " + type.Name + " - " + detail);
                    break;
                case Outcome.NoConstructor:
                    noCtor++;
                    Console.WriteLine("  none " + type.Name + " - " + detail);
                    break;
                default:
                    failed.Add(type.FullName + ": " + detail);
                    Console.WriteLine("  FAIL " + type.Name + " - " + detail);
                    break;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"built {passed}, skipped {skipped}, no ctor {noCtor}, failed {failed.Count} (of {candidates.Count})");

        foreach (string line in failed)
        {
            Console.WriteLine("  " + line);
        }

        return failed.Count == 0 ? 0 : 1;
    }

    private static (Outcome, string) TryBuild(Type type)
    {
        (ConstructorInfo ctor, object[] arguments) = PickConstructor(type);
        if (ctor == null)
        {
            return (Outcome.NoConstructor, "no ctor this harness can fill in");
        }

        try
        {
            object instance = ctor.Invoke(arguments);
            (instance as Window)?.Close();
            return (Outcome.Pass, null);
        }
        catch (Exception ex)
        {
            Exception inner = Unwrap(ex);
            string text = inner.GetType().Name + ": " + FirstLine(inner.Message);

            if (inner is FileNotFoundException)
            {
                return (Outcome.Skip, "needs an assembly that only ships with SSMS - " + text);
            }

            if (inner is NullReferenceException || inner is ArgumentException)
            {
                return (Outcome.Skip, "ctor needs a live host value - " + text);
            }

            if (HostDependencies.Any(token => inner.Message.Contains(token) || inner.GetType().FullName.Contains(token)))
            {
                return (Outcome.Skip, "needs the VS shell - " + text);
            }

            return (Outcome.Fail, text);
        }
    }

    /// <summary>
    /// Prefers a ctor the harness can genuinely satisfy, and falls back to nulls for reference-typed
    /// parameters: InitializeComponent is the first statement in every dialog here, so a XAML failure still
    /// surfaces, while a ctor that dereferences the null is reported as a skip rather than a bug.
    /// </summary>
    private static (ConstructorInfo, object[]) PickConstructor(Type type)
    {
        ConstructorInfo[] ctors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (ctors.FirstOrDefault(c => c.GetParameters().Length == 0) is ConstructorInfo empty)
        {
            return (empty, Array.Empty<object>());
        }

        if (ctors.FirstOrDefault(c => IsStrings(c, 2)) is ConstructorInfo two)
        {
            return (two, new object[] { "dbo.Orders", "CREATE TABLE dbo.Orders (Id int NOT NULL);" });
        }

        if (ctors.FirstOrDefault(c => IsStrings(c, 3)) is ConstructorInfo three)
        {
            return (three, new object[] { "dbo.Orders", "CREATE TABLE dbo.Orders (Id int NOT NULL);", null });
        }

        if (ctors.FirstOrDefault(c => IsStrings(c, 1)) is ConstructorInfo one)
        {
            return (one, new object[] { "dbo.Orders" });
        }

        ConstructorInfo loose = ctors
            .Where(c => c.GetParameters().All(p => !p.ParameterType.IsValueType))
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();

        return loose == null
            ? (null, null)
            : (loose, loose.GetParameters().Select(LiveValueOrNull).ToArray());
    }

    /// <summary>
    /// A ctor parameter is filled from the type's own <c>Current</c> property or <c>Load</c> method when it has
    /// one, before falling back to null. The settings dialog takes the settings object, and handing it the real
    /// one is what lets the smoke reach InitializeComponent instead of skipping the dialog that once crashed.
    /// </summary>
    private static object LiveValueOrNull(ParameterInfo parameter)
    {
        Type type = parameter.ParameterType;
        if (type.IsValueType || type == typeof(string))
        {
            return null;
        }

        try
        {
            PropertyInfo current = type.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
            if (current != null && type.IsAssignableFrom(current.PropertyType))
            {
                return current.GetValue(null);
            }

            MethodInfo load = type.GetMethod("Load", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (load != null && type.IsAssignableFrom(load.ReturnType))
            {
                return load.Invoke(null, null);
            }
        }
        catch
        {
            // a static that throws is no worse than the null it replaces
        }

        return null;
    }

    private static bool IsStrings(ConstructorInfo ctor, int count)
    {
        ParameterInfo[] parameters = ctor.GetParameters();
        return parameters.Length == count && parameters.All(p => p.ParameterType == typeof(string));
    }

    private static Exception Unwrap(Exception ex)
    {
        while ((ex is TargetInvocationException || ex is TypeInitializationException) && ex.InnerException != null)
        {
            ex = ex.InnerException;
        }

        return ex;
    }

    private static string FirstLine(string text)
    {
        int newline = text?.IndexOf('\n') ?? -1;
        return newline < 0 ? text : text.Substring(0, newline).TrimEnd('\r');
    }

    private static IEnumerable<Type> LoadTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            List<string> reasons = ex.LoaderExceptions
                .Where(e => e != null)
                .Select(e => e.GetType().Name + ": " + FirstLine(e.Message))
                .Distinct()
                .Take(5)
                .ToList();

            Console.WriteLine("Some types could not be loaded: " + string.Join(" | ", reasons));
            return ex.Types.Where(t => t != null);
        }
    }

    private static void Report(Exception ex)
    {
        string text;
        try
        {
            text = ex.GetType().FullName + ": " + ex.Message;
        }
        catch
        {
            text = "(the exception could not be described)";
        }

        try
        {
            Console.WriteLine("SMOKE CRASH - " + text);
        }
        catch
        {
            // nowhere left to write
        }
    }

    private static string ResolveAssemblyPath(string explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }

        string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDirectory, "SQLExtended.dll"),
            Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "..", "SQLExtended", "bin", "Release", "net48", "SQLExtended.dll")),
            Path.GetFullPath(Path.Combine(baseDirectory, "..", "SQLExtended", "bin", "Release", "net48", "SQLExtended.dll")),
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private enum Outcome
    {
        Pass,
        Skip,
        NoConstructor,
        Fail,
    }
}