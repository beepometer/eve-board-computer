using System.Globalization;
using System.Runtime.CompilerServices;

namespace EveBoardComputer.Tests;

internal static class TestCulture
{
    // Expected tool and replay output uses US number formatting.
    [ModuleInitializer]
    internal static void SetDefaultCulture() => CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("en-US");
}
