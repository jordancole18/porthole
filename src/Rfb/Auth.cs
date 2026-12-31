using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Porthole.Rfb;

public static class Auth
{
    /// <summary>Classic VNC authentication: DES over the challenge, with each key byte bit-reversed.</summary>
    public static byte[] VncResponse(string password, byte[] challenge)
    {
        var key = new byte[8];
        var bytes = Encoding.Latin1.GetBytes(password);
        bytes.AsSpan(0, Math.Min(8, bytes.Length)).CopyTo(key);
        return VncDes(key, challenge);
    }

    public static byte[] VncDes(byte[] key, byte[] data)
    {
        var reversed = new byte[8];
        for (int i = 0; i < 8; i++)
            for (int bit = 0; bit < 8; bit++)
                if ((key[i] & 1 << bit) != 0) reversed[i] |= (byte)(0x80 >> bit);

        using var des = DES.Create();
        des.Key = reversed;
        return des.EncryptEcb(data, PaddingMode.None);
    }

    /// <summary>Apple Remote Desktop authentication (macOS account name and password).</summary>
    public static void Apple(WireReader r, Stream output, string username, string password)
    {
        var generator = new BigInteger(r.U16());
        int size = r.U16();
        if (size is < 16 or > 1024) throw new RfbException("Bad key size in Apple authentication.");
        var primeBytes = r.Bytes(size);
        var prime = Big(primeBytes);
        var serverKey = Big(r.Bytes(size));
        if (prime < 3) throw new RfbException("Bad prime in Apple authentication.");

        var secret = Big(RandomNumberGenerator.GetBytes(size));
        var publicKey = Pad(BigInteger.ModPow(generator, secret, prime), size);
        var shared = Pad(BigInteger.ModPow(serverKey, secret, prime), size);

        var credentials = RandomNumberGenerator.GetBytes(128);
        PutString(credentials, 0, username);
        PutString(credentials, 64, password);

        using var aes = Aes.Create();
        aes.Key = MD5.HashData(shared);
        output.Write(aes.EncryptEcb(credentials, PaddingMode.None));
        output.Write(publicKey);

        static BigInteger Big(byte[] b) => new(b, isUnsigned: true, isBigEndian: true);

        static byte[] Pad(BigInteger value, int size)
        {
            var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
            var result = new byte[size];
            raw.CopyTo(result, size - raw.Length);
            return result;
        }

        static void PutString(byte[] target, int offset, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length > 63) throw new RfbException("The username or password is too long for this server.");
            bytes.CopyTo(target, offset);
            target[offset + bytes.Length] = 0;
        }
    }
}
