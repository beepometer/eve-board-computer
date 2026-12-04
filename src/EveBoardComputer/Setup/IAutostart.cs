namespace EveBoardComputer.Setup;

internal interface IAutostart
{
    string Label { get; }
    bool Enabled { get; set; }
}

internal static class SystemAutostart
{
    internal static IAutostart? Current { get; } =
#if WINDOWS
        new WindowsAutostart();
#else
        null;
#endif
}
