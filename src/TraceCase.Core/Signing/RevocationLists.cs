using System.Formats.Asn1;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TraceCase.Core.Signing;

/// <summary>
/// Fetches the lists of revoked certificates for the engine, which has no network. A signed file comes from outside,
/// so only addresses in certificates that a configured authority issued are ever called.
/// </summary>
public sealed class RevocationLists(HttpClient http)
{
    const int Limit = 10 * 1024 * 1024;

    /// <param name="known">Certificates that must be covered even when the file hides them.</param>
    public async Task<string[]> For(byte[] pdf, string[] roots, IEnumerable<X509Certificate2> known, CancellationToken stop = default)
    {
        var anchors = new X509Certificate2Collection();
        foreach (var pem in roots) anchors.ImportFromPem(pem);
        X509Certificate2[] all = [.. known, .. Embedded(pdf)];
        var places = all.DistinctBy(c => c.Thumbprint).Where(c => Trusted(c, anchors, all)).SelectMany(c => Addresses(c)).Distinct().ToList();
        return [.. (await Task.WhenAll(places.Select(p => Fetch(p, stop)))).Select(Convert.ToBase64String)];
    }

    /// <summary>Whether one of these authorities issued it, on whatever day.</summary>
    public static bool Trusted(X509Certificate2 certificate, X509Certificate2Collection anchors, IEnumerable<X509Certificate2> others)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(anchors);
        chain.ChainPolicy.ExtraStore.AddRange(others.ToArray());
        (chain.ChainPolicy.RevocationMode, chain.ChainPolicy.DisableCertificateDownloads) = (X509RevocationMode.NoCheck, true);
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
        return chain.Build(certificate);
    }

    async Task<byte[]> Fetch(Uri place, CancellationToken stop)
    {
        try
        {
            using var response = (await http.GetAsync(place, stop)).EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(stop);
        }
        catch (TaskCanceledException e) when (!stop.IsCancellationRequested) { throw new HttpRequestException($"{place} did not answer in time.", e); }
    }

    public static void Configure(HttpClient client) => (client.Timeout, client.MaxResponseContentBufferSize) = (TimeSpan.FromSeconds(10), Limit);

    /// <summary>CRL distribution points, RFC 5280 section 4.2.1.13.</summary>
    static IEnumerable<Uri> Addresses(X509Certificate2 certificate)
    {
        if (certificate.Extensions["2.5.29.31"] is not { } extension) return [];
        List<Uri> found = [];
        try
        {
            var points = new AsnReader(extension.RawData, AsnEncodingRules.DER).ReadSequence();
            while (points.HasData)
            {
                var point = points.ReadSequence();
                if (!point.HasData || point.PeekTag() is not { TagClass: TagClass.ContextSpecific, TagValue: 0 }) continue;
                var name = point.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0));
                if (name.PeekTag() is not { TagClass: TagClass.ContextSpecific, TagValue: 0 }) continue;
                var full = name.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0));
                while (full.HasData)
                    if (full.PeekTag() is not { TagClass: TagClass.ContextSpecific, TagValue: 6 }) full.ReadEncodedValue();
                    else if (Uri.TryCreate(full.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6)), UriKind.Absolute, out var place)
                        && place.Scheme is "http" or "https")
                    {
                        // The addresses of one point are copies of the same list.
                        found.Add(place);
                        break;
                    }
            }
        }
        catch (AsnContentException) { }
        return found;
    }

    /// <summary>Every certificate that the signatures and time stamps in the file carry.</summary>
    internal static List<X509Certificate2> Embedded(byte[] pdf)
    {
        List<X509Certificate2> found = [];
        foreach (var (before, after) in CompanySigner.Gaps(pdf))
        {
            try
            {
                // The space behind the signature is filled with zeros.
                var padded = Convert.FromHexString(Encoding.ASCII.GetString(pdf, before + 1, after - before - 2));
                AsnDecoder.ReadEncodedValue(padded, AsnEncodingRules.BER, out _, out _, out var length);
                Collect(padded[..length], found, 0);
            }
            catch (Exception e) when (e is FormatException or AsnContentException or CryptographicException) { }
        }
        return found;
    }

    /// <summary>A signature, its time stamp and nothing deeper. A made-up file could nest them without end.</summary>
    static void Collect(byte[] encoded, List<X509Certificate2> found, int depth)
    {
        if (depth > 1) return;
        var cms = new SignedCms();
        cms.Decode(encoded);
        found.AddRange(cms.Certificates);
        foreach (var signer in cms.SignerInfos)
            foreach (var attribute in signer.UnsignedAttributes)
                if (attribute.Oid.Value == "1.2.840.113549.1.9.16.2.14")
                    foreach (var token in attribute.Values) Collect(token.RawData, found, depth + 1);
    }
}
