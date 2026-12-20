using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CurrenteCalamo;

internal static class Pairing
{
    // The TLS name and proof prefix are part of the v1 wire protocol, independent of branding.
    private const string TlsName = "CrossDeviceCursor";
    private static ReadOnlySpan<byte> ProofPrefix => "CrossDeviceCursor/v1"u8;

    // 24 random symbols, 120 bits. Do not allow a user-selected short PIN.
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public static string Generate() => RandomNumberGenerator.GetString(Alphabet, 24);
    public static string Normalize(string code) =>
        code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
    public static bool Valid(string code) => code.Length == 24 && code.All(Alphabet.Contains);
    public static string Display(string code) => string.Join("-", code.Chunk(4).Select(c => new string(c)));

    public static X509Certificate2 CreateServerCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + TlsName, rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var self = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Windows Schannel needs a key container for the life of the SslStream.
        return X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null);
    }

    public static async Task AuthenticateAsync(SslStream tls, X509Certificate2? certificate,
        string code, CancellationToken token)
    {
        if (!Valid(code)) throw new AuthenticationException("配对码格式不正确");
        bool server = certificate != null;
        if (server)
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate, AllowRenegotiation = false, AllowTlsResume = false
            }, token);
        }
        else
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = TlsName, AllowRenegotiation = false, AllowTlsResume = false,
                // Trust is established below with a proof bound to this exact certificate.
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0
            }, token);
        }
        if (!tls.IsEncrypted || tls.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13))
            throw new AuthenticationException("需要 TLS 1.2 或更高版本");

        // No settings or input before mutual proof. Binding both fresh nonces and
        // the TLS leaf prevents forwarding a proof through another TLS endpoint.
        byte[] fingerprint = (server ? tls.LocalCertificate : tls.RemoteCertificate)!
            .GetCertHash(HashAlgorithmName.SHA256);
        byte[] local = RandomNumberGenerator.GetBytes(32), peer = new byte[32];
        await tls.WriteAsync(local, token);
        await tls.ReadExactlyAsync(peer, token);
        byte[] clientNonce = server ? peer : local, serverNonce = server ? local : peer;
        byte[] secret = Encoding.ASCII.GetBytes(code);
        byte[] Proof(bool fromServer) => HMACSHA256.HashData(secret.AsSpan(),
            [.. ProofPrefix, (byte)(fromServer ? 1 : 0), .. fingerprint, .. clientNonce, .. serverNonce]);
        try
        {
            await tls.WriteAsync(Proof(server), token);
            byte[] proof = new byte[32];
            await tls.ReadExactlyAsync(proof, token);
            if (!CryptographicOperations.FixedTimeEquals(proof, Proof(!server)))
                throw new AuthenticationException("配对码不匹配");
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
