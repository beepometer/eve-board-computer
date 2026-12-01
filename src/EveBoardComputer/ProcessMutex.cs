namespace EveBoardComputer;

/// <summary>Named locks shared by the app's processes.</summary>
internal static class ProcessMutex
{
    internal static string LocalName(string name)
        => OperatingSystem.IsWindows() ? $@"Local\{name}" : name;

    internal static Mutex Open(string name)
    {
        if (OperatingSystem.IsWindows()) return new Mutex(false, name);
        return new Mutex(false, name, new NamedWaitHandleOptions
        {
            CurrentUserOnly = true,
            CurrentSessionOnly = false
        }, out _);
    }
}
