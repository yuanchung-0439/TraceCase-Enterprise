using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using TraceCase.Core.Jobs;
using TraceCase.Core.Signing;

namespace TraceCase.Tests;

/// <summary>A test authority with a company certificate and a time-stamping service that runs OpenSSL.</summary>
public sealed class Authority : IDisposable
{
    public readonly string Folder = Directory.CreateTempSubdirectory("tc-sign-").FullName;
    readonly X509Certificate2 root;
    public X509Certificate2 Company { get; }
    public string Roots => Path.Combine(Folder, "root.pem");

    public Authority(int days = 365)
    {
        var key = RSA.Create(2048);
        var request = Request("測試根憑證", key);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-2), DateTimeOffset.UtcNow.AddYears(5));
        File.WriteAllText(Roots, root.ExportCertificatePem());
        Company = Issue("示範股份有限公司", days);
        using var stamping = Issue("測試時間戳", 365, timeStamping: true);
        File.WriteAllText(Path.Combine(Folder, "tsa.pem"), stamping.ExportCertificatePem());
        File.WriteAllText(Path.Combine(Folder, "tsa.key"), stamping.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(Path.Combine(Folder, "serial"), "01\n");
        File.WriteAllText(Path.Combine(Folder, "tsa.cnf"), """
            [tsa]
            default_tsa = one
            [one]
            serial = serial
            crypto_device = builtin
            signer_cert = tsa.pem
            signer_key = tsa.key
            signer_digest = sha256
            default_policy = 1.2.3.4.1
            digests = sha256
            ess_cert_id_alg = sha256
            """);
    }

    static CertificateRequest Request(string name, RSA key) => new(new X500DistinguishedName("CN=" + name), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    /// <summary>Where the certificates of people say that their list is.</summary>
    public const string ListAddress = "http://crl.test/people.crl";

    /// <summary>For one person's own card.</summary>
    public X509Certificate2 Card(string name, int days = 365, string list = ListAddress) => Issue(name, days, list: list);

    /// <summary>The list of cards that no longer count.</summary>
    public byte[] List(params X509Certificate2[] revoked)
    {
        var made = new CertificateRevocationListBuilder();
        foreach (var card in revoked) made.AddEntry(card);
        return made.Build(root, 1, DateTimeOffset.UtcNow.AddDays(7), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    X509Certificate2 Issue(string name, int days, bool timeStamping = false, string? list = null)
    {
        var key = RSA.Create(2048);
        var request = Request(name, key);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        if (list is not null) request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([list]));
        if (timeStamping) request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], true));
        using var bare = request.Create(root, DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddDays(days), RandomNumberGenerator.GetBytes(8));
        return bare.CopyWithPrivateKey(key);
    }

    /// <summary>OpenSSL 3. The one that comes with macOS is a different program.</summary>
    static readonly string Openssl = Environment.GetEnvironmentVariable("OPENSSL") ?? (File.Exists("/opt/homebrew/bin/openssl") ? "/opt/homebrew/bin/openssl" : "openssl");

    /// <summary>A missing tool throws, so these checks can never be skipped quietly.</summary>
    public (int Exit, string Text) Run(string tool, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(tool == "openssl" ? Openssl : tool, args)
        { WorkingDirectory = Folder, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, text + error.Result);
    }

    public byte[] Stamp(byte[] query)
    {
        var name = Guid.NewGuid().ToString("n");
        File.WriteAllBytes(Path.Combine(Folder, name + ".tsq"), query);
        var (exit, text) = Run("openssl", "ts", "-reply", "-config", "tsa.cnf", "-queryfile", name + ".tsq", "-out", name + ".tsr");
        return exit == 0 ? File.ReadAllBytes(Path.Combine(Folder, name + ".tsr")) : throw new InvalidOperationException(text);
    }

    /// <summary>Whether two programs that share no code with the platform accept the signature.</summary>
    public (bool Pdfsig, bool Openssl) Check(byte[] pdf)
    {
        if (!Directory.Exists(Path.Combine(Folder, "nss")))
        {
            Directory.CreateDirectory(Path.Combine(Folder, "nss"));
            Assert.Equal(0, Run("certutil", "-N", "-d", "sql:nss", "--empty-password").Exit);
            Assert.Equal(0, Run("certutil", "-A", "-d", "sql:nss", "-n", "ca", "-t", "CT,C,C", "-i", "root.pem").Exit);
        }
        File.WriteAllBytes(Path.Combine(Folder, "signed.pdf"), pdf);
        var seen = Run("pdfsig", "-nssdir", "sql:nss", "signed.pdf").Text;
        var range = Regex.Match(Encoding.Latin1.GetString(pdf), @"/ByteRange\s*\[\s*0 (\d+) (\d+) (\d+)");
        var (a, b) = (int.Parse(range.Groups[1].Value), int.Parse(range.Groups[2].Value));
        File.WriteAllBytes(Path.Combine(Folder, "content"), [.. pdf[..a], .. pdf[b..]]);
        File.WriteAllBytes(Path.Combine(Folder, "cms"), Convert.FromHexString(Encoding.ASCII.GetString(pdf[(a + 1)..(b - 1)])));
        var cms = Run("openssl", "cms", "-verify", "-cades", "-binary", "-inform", "DER", "-in", "cms", "-content", "content", "-CAfile", "root.pem", "-purpose", "any", "-out", "ignored");
        return (seen.Contains("Signature is Valid") && seen.Contains("Certificate is Trusted") && seen.Contains("Total document signed"), cms.Exit == 0);
    }

    public void Dispose()
    {
        Directory.Delete(Folder, true);
        root.Dispose();
        Company.Dispose();
    }
}

/// <summary>Signs, counts, and refuses to give the key away, like a hardware key.</summary>
public sealed class LockedKey(RSA inner) : RSA
{
    public int Asked;
    public override int KeySize => inner.KeySize;
    public override RSAParameters ExportParameters(bool includePrivateParameters) =>
        includePrivateParameters ? throw new CryptographicException("This key never leaves its device.") : inner.ExportParameters(false);
    public override void ImportParameters(RSAParameters parameters) => throw new NotSupportedException();
    public override byte[] SignHash(byte[] hash, HashAlgorithmName hashAlgorithm, RSASignaturePadding padding)
    {
        Asked++;
        return inner.SignHash(hash, hashAlgorithm, padding);
    }
}

public sealed class TestKeys(Authority authority) : SignatureKeys(null)
{
    public readonly LockedKey Key = new(authority.Company.GetRSAPrivateKey()!);
    public override bool Ready => true;
    public override CompanyKey Current() => new(authority.Company, Key, []);
}

/// <summary>Stands in for the network to the time-stamping service.</summary>
public sealed class TimestampLine(Authority authority) : HttpMessageHandler
{
    public bool Down;
    public HttpStatusCode Status = HttpStatusCode.OK;
    public Func<byte[], byte[]> Change = query => query;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
    {
        if (Down) throw new HttpRequestException("no route");
        if (Status != HttpStatusCode.OK) return new(Status);
        Assert.Equal("application/timestamp-query", request.Content!.Headers.ContentType!.MediaType);
        var answer = authority.Stamp(Change(await request.Content.ReadAsByteArrayAsync(stop)));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(answer) { Headers = { ContentType = new MediaTypeHeaderValue("application/timestamp-reply") } } };
    }
}

/// <summary>Stands in for the network to the authority's list of revoked certificates.</summary>
public sealed class ListLine(Authority authority) : HttpMessageHandler
{
    public bool Down;
    public readonly List<string> Asked = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
    {
        Asked.Add(request.RequestUri!.ToString());
        return Down ? throw new HttpRequestException("no route") : Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(authority.List()) });
    }
}

/// <summary>The smallest PDFs that the real tools accept, and what the engine does to them.</summary>
public static class Pdfs
{
    static byte[] Write(byte[] start, int previous, int size, params (int Number, string Body)[] objects)
    {
        var text = new StringBuilder();
        var offsets = new List<string>();
        foreach (var (number, body) in objects)
        {
            offsets.Add($"{number} 1\n{start.Length + text.Length:0000000000} 00000 n \n");
            text.Append($"{number} 0 obj\n{body}\nendobj\n");
        }
        var xref = start.Length + text.Length;
        text.Append("xref\n").Append(previous == 0 ? "0 1\n0000000000 65535 f \n" : "").AppendJoin("", offsets);
        text.Append($"trailer\n<</Size {size}/Root 1 0 R{(previous == 0 ? "" : $"/Prev {previous}")}>>\nstartxref\n{xref}\n%%EOF\n");
        return [.. start, .. Encoding.Latin1.GetBytes(text.ToString())];
    }

    const string Page = "<</Type/Page/Parent 2 0 R/MediaBox[0 0 300 300]/Contents 4 0 R/Resources<</Font<</F1<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>>>>>";

    public static byte[] Plain(string text)
    {
        var stream = $"BT /F1 18 Tf 20 200 Td ({text}) Tj ET";
        return Write("%PDF-1.7\n"u8.ToArray(), 0, 5, (1, "<</Type/Catalog/Pages 2 0 R>>"), (2, "<</Type/Pages/Count 1/Kids[3 0 R]>>"),
            (3, Page + ">>"), (4, $"<</Length {stream.Length}>>stream\n{stream}\nendstream"));
    }

    /// <summary>What the program on a person's computer makes with their card.</summary>
    public static byte[] SignedBy(X509Certificate2 card, byte[] file)
    {
        var (pdf, place) = Prepare(file);
        var cms = new SignedCms(new ContentInfo((byte[])[.. pdf[..place.Before], .. pdf[place.After..]]), detached: true);
        cms.ComputeSignature(new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, card) { IncludeOption = X509IncludeOption.EndCertOnly });
        Encoding.ASCII.GetBytes(Convert.ToHexStringLower(cms.Encode())).CopyTo(pdf, place.Before + 1);
        return pdf;
    }

    public static (byte[] Pdf, SealResult Place) Prepare(byte[] approved)
    {
        const string hole = "/ByteRange [0 0000000000 0000000000 0000000000]";
        var previous = int.Parse(Regex.Match(Encoding.Latin1.GetString(approved), @"startxref\s+(\d+)\s+%%EOF\s*$").Groups[1].Value);
        var pdf = Write(approved, previous, 7,
            (1, "<</Type/Catalog/Pages 2 0 R/AcroForm<</Fields[5 0 R]/SigFlags 3>>>>"), (3, Page + "/Annots[5 0 R]>>"),
            (5, "<</Type/Annot/Subtype/Widget/FT/Sig/T(TraceCase1)/Rect[0 0 0 0]/F 132/P 3 0 R/V 6 0 R>>"),
            (6, $"<</Type/Sig/Filter/Adobe.PPKLite/SubFilter/ETSI.CAdES.detached{hole}/Contents <{new string('0', 32768)}>>>"));
        var text = Encoding.Latin1.GetString(pdf);
        var before = text.LastIndexOf("/Contents <", StringComparison.Ordinal) + "/Contents ".Length;
        var after = before + 32770;
        var range = $"/ByteRange [0 {before} {after} {pdf.Length - after}]".PadRight(hole.Length);
        Encoding.Latin1.GetBytes(range).CopyTo(pdf, text.LastIndexOf(hole, StringComparison.Ordinal));
        return (pdf, new(before, after, pdf.Length));
    }
}
