using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace EveBoardComputer.Auth;

internal interface ILoginSecretStore
{
    byte[]? Read(bool allowInteraction);
    void Write(byte[] data, bool allowInteraction);
    ILoginSecretStore Recovery(string fingerprint);
}

internal sealed class LoginSecretUnavailableException(int? status = null)
    : IOException("EVE logins unavailable. Unlock the macOS Keychain and allow access.")
{
    internal int? Status { get; } = status;
}

[SupportedOSPlatform("macos")]
internal sealed class MacKeychain(string account, string service = MacKeychain.AppService) : ILoginSecretStore
{
    internal const string AppService = "com.eve-board-computer.eve-logins";
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int NotFound = -25300;
    private static readonly object InteractionLock = new();
    private readonly byte[] _service = Encoding.UTF8.GetBytes(service);
    private readonly byte[] _account = Encoding.UTF8.GetBytes(account);

    public ILoginSecretStore Recovery(string fingerprint) => new MacKeychain($"{account}.{fingerprint}", service + ".recovery");

    public byte[]? Read(bool allowInteraction) => WithKeychain(allowInteraction, keychain =>
    {
        var status = SecKeychainFindGenericPassword(keychain, _service.Length, _service, _account.Length, _account,
            out var length, out var password, out var item);
        try
        {
            if (status == NotFound) return null;
            Check(status);
            var data = new byte[length];
            Marshal.Copy(password, data, 0, length);
            return data;
        }
        finally
        {
            if (password != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, password);
            if (item != IntPtr.Zero) CFRelease(item);
        }
    });

    public void Write(byte[] data, bool allowInteraction) => WithKeychain(allowInteraction, keychain =>
    {
        var status = FindItem(keychain, out var item);
        try
        {
            if (status == NotFound)
                Check(SecKeychainAddGenericPassword(keychain, _service.Length, _service, _account.Length, _account,
                    data.Length, data, out item));
            else
            {
                Check(status);
                Check(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, data.Length, data));
            }
            return true;
        }
        finally { if (item != IntPtr.Zero) CFRelease(item); }
    });

    internal void Delete() => WithKeychain(false, keychain =>
    {
        var status = FindItem(keychain, out var item);
        try
        {
            if (status != NotFound)
            {
                Check(status);
                Check(SecKeychainItemDelete(item));
            }
            return true;
        }
        finally { if (item != IntPtr.Zero) CFRelease(item); }
    });

    private int FindItem(IntPtr keychain, out IntPtr item) =>
        FindGenericPasswordItem(keychain, _service.Length, _service, _account.Length, _account,
            IntPtr.Zero, IntPtr.Zero, out item);

    private static T WithKeychain<T>(bool allowInteraction, Func<IntPtr, T> action)
    {
        // The login keychain supports ordinary CLI executables as well as app bundles.
        // Disable prompts for background reads and restore the process setting after each call.
        lock (InteractionLock)
        {
            Check(SecKeychainGetUserInteractionAllowed(out var previous));
            Check(SecKeychainSetUserInteractionAllowed(allowInteraction));
            try
            {
                Check(SecKeychainCopyDefault(out var keychain));
                try
                {
                    if (!allowInteraction)
                    {
                        const uint unlocked = 1;
                        Check(SecKeychainGetStatus(keychain, out var status));
                        if ((status & unlocked) == 0) throw new LoginSecretUnavailableException();
                    }
                    return action(keychain);
                }
                finally { CFRelease(keychain); }
            }
            finally { SecKeychainSetUserInteractionAllowed(previous); }
        }
    }

    private static void Check(int status)
    {
        if (status != 0) throw new LoginSecretUnavailableException(status);
    }

    [DllImport(Security)]
    private static extern int SecKeychainCopyDefault(out IntPtr keychain);
    [DllImport(Security)]
    private static extern int SecKeychainGetStatus(IntPtr keychain, out uint status);
    [DllImport(Security)]
    private static extern int SecKeychainGetUserInteractionAllowed([MarshalAs(UnmanagedType.I1)] out bool state);
    [DllImport(Security)]
    private static extern int SecKeychainSetUserInteractionAllowed([MarshalAs(UnmanagedType.I1)] bool state);
    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain, int serviceLength, byte[] service,
        int accountLength, byte[] account, out int passwordLength, out IntPtr password, out IntPtr item);
    [DllImport(Security, EntryPoint = nameof(SecKeychainFindGenericPassword))]
    private static extern int FindGenericPasswordItem(IntPtr keychain, int serviceLength, byte[] service,
        int accountLength, byte[] account, IntPtr passwordLength, IntPtr password, out IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, int serviceLength, byte[] service,
        int accountLength, byte[] account, int passwordLength, byte[] password, out IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes,
        int passwordLength, byte[] password);
    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr handle);
}
