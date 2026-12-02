using System;
using System.Runtime.CompilerServices;

namespace System.Runtime.CompilerServices
{
    /// <summary>The .NET Framework 4.8 reference assemblies do not carry this attribute; Roslyn goes by the name.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ModuleInitializerAttribute : Attribute
    {
    }
}

namespace SQLExtended.Tests
{
    /// <summary>
    /// Pins the interface language to English for the whole test run.
    /// </summary>
    /// <remarks>
    /// <c>Loc</c> resolves its language from <c>SQLEXTENDED_LANG</c> and then from the process's UI culture, which on
    /// a Chinese Windows box is <c>zh-CN</c>. Several tests assert on text the production code produces —
    /// <c>ChangeScriptTests</c> looks for "[Gone] is dropped" in a warning — so a run on a localized machine would
    /// fail on the machine's culture rather than on the code. A module initializer runs before any test and before
    /// <c>Loc</c> is first touched (it keeps a lazy singleton), which makes the run culture-independent. The Chinese
    /// catalogue is still exercised: <c>LocalizationTests</c> reads both JSON files directly, and the VSCT test
    /// reads the translated command table.
    /// </remarks>
    internal static class TestCulture
    {
        [ModuleInitializer]
        internal static void PinEnglish() => Environment.SetEnvironmentVariable("SQLEXTENDED_LANG", "en");
    }
}