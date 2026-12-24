using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using TraceCase.Core.Jobs;

namespace TraceCase.Core.Signing;

/// <summary>Signing again would not help. A person has to look at it.</summary>
public sealed class SealRefused(string code) : Exception(code)
{
    public string Code => Message;
}

public sealed record Sealed(byte[] Pdf, X509Certificate2 Certificate);

/// <summary>
/// Puts the company's signature into the space the engine left. The engine reads files from outside, so its
/// result is not trusted: this signs only what people approved plus one page, with nothing left out.
/// </summary>
public sealed partial class CompanySigner(SignatureKeys keys, TimestampClient time, TimeProvider clock)
{
    [GeneratedRegex(@"/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]")]
    private static partial Regex Ranges();

    public async Task<Sealed> Sign(byte[] prepared, SealResult place, byte[] approved, CancellationToken stop = default)
    {
        if (!Sound(prepared, place, approved)) throw new SealRefused("prepared_changed");
        return new(Fill(prepared, place, await Detached([.. prepared.AsSpan(0, place.Before), .. prepared.AsSpan(place.After)], stop)), keys.Current().Certificate);
    }

    /// <summary>A trusted time over a signed file and everything that was added to it.</summary>
    public async Task<byte[]> TimeStamp(byte[] prepared, SealResult place, byte[] signed, CancellationToken stop = default)
    {
        if (!Sound(prepared, place, signed)) throw new SealRefused("prepared_changed");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(prepared.AsSpan(0, place.Before));
        digest.AppendData(prepared.AsSpan(place.After));
        return Fill(prepared, place, await time.Stamp(digest.GetHashAndReset(), stop));
    }

    static byte[] Fill(byte[] prepared, SealResult place, byte[] content)
    {
        var hex = Convert.ToHexStringLower(content);
        if (hex.Length > place.After - place.Before - 2) throw new SealRefused("signature_too_large");
        var signed = prepared.ToArray();
        Encoding.ASCII.GetBytes(hex).CopyTo(signed, place.Before + 1);
        return signed;
    }

    /// <summary>Where the signatures in a file are, with their angle brackets.</summary>
    internal static IEnumerable<(int Before, int After)> Gaps(byte[] pdf)
    {
        foreach (Match range in Ranges().Matches(Encoding.Latin1.GetString(pdf)))
            if (int.TryParse(range.Groups[2].Value, out var before) && int.TryParse(range.Groups[3].Value, out var after)
                && before + 2 < after && after <= pdf.Length && pdf[before] == '<' && pdf[after - 1] == '>') yield return (before, after);
    }

    /// <summary>A time-stamped CMS signature that does not contain what it signs.</summary>
    public async Task<byte[]> Detached(byte[] content, CancellationToken stop = default)
    {
        var (certificate, key, chain) = keys.Current();
        var now = clock.GetUtcNow();
        if (now < certificate.NotBefore || now > certificate.NotAfter) throw new SealRefused("certificate_expired");
        var cms = new SignedCms(new ContentInfo(content), detached: true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate, key)
        { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.None };
        signer.Certificates.Add(certificate);
        signer.Certificates.AddRange(chain);
        signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.47", SigningCertificate(certificate)));
        cms.ComputeSignature(signer);
        cms.SignerInfos[0].AddUnsignedAttribute(new AsnEncodedData("1.2.840.113549.1.9.16.2.14", await time.Stamp(cms.SignerInfos[0], stop)));
        return cms.Encode();
    }

    static bool Sound(byte[] prepared, SealResult place, byte[] approved)
    {
        var (before, after) = (place.Before, place.After);
        if (before <= approved.Length || after <= before + 2 || after >= prepared.Length || !prepared.AsSpan().StartsWith(approved)) return false;
        if (prepared[before] != '<' || prepared[after - 1] != '>' || prepared.AsSpan(before + 1, after - before - 2).ContainsAnyExcept((byte)'0')) return false;
        // Exactly one range in the added part, and it covers everything but the space for the signature.
        var ranges = Ranges().Matches(Encoding.Latin1.GetString(prepared, approved.Length, prepared.Length - approved.Length));
        return ranges.Count == 1 && ranges[0].Groups.Values.Skip(1).Select(g => g.Value).SequenceEqual(["0", $"{before}", $"{after}", $"{prepared.Length - after}"]);
    }

    /// <summary>signing-certificate-v2 (RFC 5035). It ties the signature to this certificate, as PAdES requires.</summary>
    static byte[] SigningCertificate(X509Certificate2 certificate)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
            writer.WriteOctetString(SHA256.HashData(certificate.RawData));
        return writer.Encode();
    }
}
