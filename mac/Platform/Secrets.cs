using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Porthole.Data;

/// <summary>
/// Encrypts passwords with a key kept in the macOS Keychain, so the saved file is useless without this
/// Mac account. macOS may ask once whether Porthole can use its key after the app has been updated.
/// </summary>
public static class Secrets
{
    private const string Service = "Porthole", Account = "Saved passwords";
    private static readonly object Lock = new();
    private static byte[]? _key;

    public static string Protect(string password)
    {
        byte[] text = Encoding.UTF8.GetBytes(password), all = new byte[12 + 16 + text.Length];
        RandomNumberGenerator.Fill(all.AsSpan(0, 12));
        using var aes = new AesGcm(Key(create: true)!, 16);
        aes.Encrypt(all.AsSpan(0, 12), text, all.AsSpan(28), all.AsSpan(12, 16));
        return Convert.ToBase64String(all);
    }

    public static string Unprotect(string encrypted)
    {
        try
        {
            byte[] all = Convert.FromBase64String(encrypted);
            if (all.Length < 28 || Key(create: false) is not { } key) return "";
            var text = new byte[all.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), text);
            return Encoding.UTF8.GetString(text);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or IOException) { return ""; }
    }

    private static byte[]? Key(bool create)
    {
        lock (Lock)
        {
            if (_key != null) return _key;
            byte[] service = Encoding.UTF8.GetBytes(Service), account = Encoding.UTF8.GetBytes(Account);
            int status = SecKeychainFindGenericPassword(0, (uint)service.Length, service, (uint)account.Length, account, out uint length, out IntPtr data, 0);
            if (status == 0)
            {
                var found = new byte[length];
                Marshal.Copy(data, found, 0, found.Length);
                SecKeychainItemFreeContent(0, data);
                if (found.Length == 32) return _key = found;
                throw new IOException("Porthole's key in the Keychain is damaged.");
            }
            if (status != -25300 /* not found */) throw new IOException($"The Keychain didn't let Porthole use its key ({status}).");
            if (!create) return null;
            byte[] key = RandomNumberGenerator.GetBytes(32);
            status = SecKeychainAddGenericPassword(0, (uint)service.Length, service, (uint)account.Length, account, (uint)key.Length, key, 0);
            if (status != 0) throw new IOException($"The Keychain couldn't save Porthole's key ({status}).");
            return _key = key;
        }
    }

    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account, out uint length, out IntPtr data, IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account, uint length, byte[] data, IntPtr item);
    [DllImport(Security)] private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
}
