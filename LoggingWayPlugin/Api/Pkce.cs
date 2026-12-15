using System.Security.Cryptography;
using System.Text;

namespace LoggingWayPlugin.Api;

internal readonly record struct Pkce(string Verifier, string Challenge)
{
    public static Pkce Create()
    {
        var verifier = RandomToken(32);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new Pkce(verifier, challenge);
    }

    public static string RandomToken(int bytes = 16) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
