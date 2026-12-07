using FrogPlug.Core;

namespace FrogPlug.Tests;

public sealed class DirectProfileTests
{
    [Fact]
    public void Direct_user_uuid_is_deterministic_version_5_uuid()
    {
        var source = Guid.Parse("860f21a4-97c6-443a-937d-57c2f7d81704");

        var first = DirectProfile.UserUuid(source);
        var second = DirectProfile.UserUuid(source);

        Assert.Equal(first, second);
        Assert.Equal(5, first.Version);
        Assert.Equal(2, (first.ToByteArray()[8] >> 6) & 0x03);
        Assert.NotEqual(source, first);
    }
}
