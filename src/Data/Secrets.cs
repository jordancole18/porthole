using System.Security.Cryptography;
using System.Text;

namespace Porthole.Data;

/// <summary>Encrypts passwords so that only this Windows account can read them. The Mac app has its own version.</summary>
public static class Secrets
{
    public static string Protect(string password) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));

    public static string Unprotect(string encrypted)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
    }
}
