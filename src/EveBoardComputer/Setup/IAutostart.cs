namespace EveBoardComputer.Setup;

internal interface IAutostart
{
    string Label { get; }
    bool Enabled { get; set; }
}

internal static class SystemAutostart
{
    internal static IAutostart? Desktop { get; } =
#if WINDOWS
        new WindowsAutostart("--desktop");
#else
        UnixAutostart.Create();
#endif
}
