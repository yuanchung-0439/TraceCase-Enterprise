using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TraceCase.Core.Signing;

public sealed record CompanyKey(X509Certificate2 Certificate, RSA Key, X509Certificate2[] Chain);

/// <summary>
/// The company's key. This one reads a PKCS#12 file. A key service replaces it with an RSA that signs remotely,
/// and nothing else changes, because the key itself is never asked for.
/// </summary>
public class SignatureKeys(string? path, string? password = null)
{
    CompanyKey? loaded;

    public virtual bool Ready => !string.IsNullOrEmpty(path);

    public virtual CompanyKey Current()
    {
        if (loaded is not null) return loaded;
        // macOS cannot keep a key in memory only. Production runs on Linux.
        var storage = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        var all = X509CertificateLoader.LoadPkcs12CollectionFromFile(path ?? throw new InvalidOperationException("Signing:Pkcs12Path is not set."), password, storage);
        var own = all.Single(c => c.HasPrivateKey);
        return loaded = new(own, own.GetRSAPrivateKey() ?? throw new InvalidOperationException("The company certificate needs an RSA key."), [.. all.Where(c => c != own)]);
    }
}
