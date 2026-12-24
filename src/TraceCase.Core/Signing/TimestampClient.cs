using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using Microsoft.Extensions.Configuration;

namespace TraceCase.Core.Signing;

/// <summary>Asks a time-stamping service (RFC 3161) when a signature existed. The service sees a digest, never the file.</summary>
public sealed class TimestampClient(HttpClient http, IConfiguration configuration)
{
    public Task<byte[]> Stamp(SignerInfo signer, CancellationToken stop) =>
        Ask(Rfc3161TimestampRequest.CreateFromSignerInfo(signer, HashAlgorithmName.SHA256, requestSignerCertificates: true, nonce: RandomNumberGenerator.GetBytes(8)), stop);

    public Task<byte[]> Stamp(byte[] sha256, CancellationToken stop) =>
        Ask(Rfc3161TimestampRequest.CreateFromHash(sha256, HashAlgorithmName.SHA256, requestSignerCertificates: true, nonce: RandomNumberGenerator.GetBytes(8)), stop);

    async Task<byte[]> Ask(Rfc3161TimestampRequest request, CancellationToken stop)
    {
        using var body = new ByteArrayContent(request.Encode()) { Headers = { ContentType = new MediaTypeHeaderValue("application/timestamp-query") } };
        byte[] answer;
        try
        {
            using var response = await http.PostAsync(configuration["Signing:TimestampUrl"] ?? throw new InvalidOperationException("Signing:TimestampUrl is not set."), body, stop);
            // A wrong address or an ended contract does not mend itself. Too many requests or a slow answer does.
            if ((int)response.StatusCode is >= 400 and < 500 and not (408 or 429)) throw new SealRefused("timestamp_refused");
            answer = await response.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync(stop);
        }
        catch (TaskCanceledException e) when (!stop.IsCancellationRequested) { throw new HttpRequestException("The time-stamping service did not answer in time.", e); }
        // Checks the digest and the number this request was given.
        try { return request.ProcessResponse(answer, out _).AsSignedCms().Encode(); }
        catch (CryptographicException) { throw new SealRefused("timestamp_refused"); }
    }
}
