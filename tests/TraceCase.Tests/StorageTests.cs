using System.Security.Cryptography;
using TraceCase.Core.Documents;
using TraceCase.Core.Storage;

namespace TraceCase.Tests;

public class StorageTests(Fixture fixture)
{
    [Fact]
    public async Task A_large_stream_is_written_in_parts_and_reads_back_identical()
    {
        var bytes = RandomNumberGenerator.GetBytes(ObjectStore.PartSize * 2 + 77);
        var key = Guid.NewGuid().ToString();
        var (sha, _) = await fixture.Objects.Write(Zone.L3, key, new MemoryStream(bytes));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha);
        await using (var read = await fixture.Objects.Open(Zone.L3, key))
            Assert.Equal(sha, Convert.ToHexStringLower(await SHA256.HashDataAsync(read)));

        await Assert.ThrowsAsync<ObjectMissing>(() => fixture.Objects.Open(Zone.L2, key)); // Zones do not share keys.
        await fixture.Objects.Delete(Zone.L3, key);
        await fixture.Objects.Delete(Zone.L3, key);
        await Assert.ThrowsAsync<ObjectMissing>(() => fixture.Objects.Open(Zone.L3, key));
    }

    [Fact]
    public void Each_level_has_its_own_zone() =>
        Assert.Equal([Zone.L1, Zone.L2, Zone.L3, Zone.L4, Zone.L5], Enum.GetValues<Level>().Select(ObjectStore.ZoneOf));
}
