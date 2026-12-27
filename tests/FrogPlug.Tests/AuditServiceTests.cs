using FrogPlug.Server.Data;
using FrogPlug.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace FrogPlug.Tests;

public sealed class AuditServiceTests
{
    [Fact]
    public async Task DeleteByIds_removes_only_selected_entries()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var audit = new AuditService(fixture.Db, new HttpContextAccessor());
        fixture.Db.AuditLogs.AddRange(
            new AuditLog { At = DateTime.UtcNow, AdminLogin = "admin", Action = AuditActions.LoginOk },
            new AuditLog { At = DateTime.UtcNow, AdminLogin = "admin", Action = AuditActions.Logout },
            new AuditLog { At = DateTime.UtcNow, AdminLogin = "other", Action = AuditActions.LoginFail });
        await fixture.Db.SaveChangesAsync();

        var ids = await fixture.Db.AuditLogs.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
        var deleted = await audit.DeleteByIds([ids[0], ids[2]]);

        Assert.Equal(2, deleted);
        var remaining = await fixture.Db.AuditLogs.ToListAsync();
        Assert.Single(remaining);
        Assert.Equal(ids[1], remaining[0].Id);
    }

    [Fact]
    public async Task DeleteFiltered_removes_matching_entries()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var audit = new AuditService(fixture.Db, new HttpContextAccessor());
        var day = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        fixture.Db.AuditLogs.AddRange(
            new AuditLog { At = day, AdminLogin = "admin", Action = AuditActions.LoginOk },
            new AuditLog { At = day.AddDays(1), AdminLogin = "admin", Action = AuditActions.LoginOk },
            new AuditLog { At = day, AdminLogin = "other", Action = AuditActions.LoginOk });
        await fixture.Db.SaveChangesAsync();

        var deleted = await audit.DeleteFiltered(AuditActions.LoginOk, "admin", day);

        Assert.Equal(1, deleted);
        Assert.Equal(2, await fixture.Db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task ClearAll_removes_all_entries()
    {
        await using var fixture = await ServiceFixture.CreateAsync();
        var audit = new AuditService(fixture.Db, new HttpContextAccessor());
        fixture.Db.AuditLogs.AddRange(
            new AuditLog { At = DateTime.UtcNow, AdminLogin = "admin", Action = AuditActions.LoginOk },
            new AuditLog { At = DateTime.UtcNow, AdminLogin = "other", Action = AuditActions.Logout });
        await fixture.Db.SaveChangesAsync();

        var deleted = await audit.ClearAll();

        Assert.Equal(2, deleted);
        Assert.Empty(await fixture.Db.AuditLogs.ToListAsync());
    }
}
