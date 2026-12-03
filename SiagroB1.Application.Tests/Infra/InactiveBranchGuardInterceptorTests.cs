using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Interceptors;

namespace SiagroB1.Application.Tests.Infra;

public class InactiveBranchGuardInterceptorTests
{
    private static AppDbContext NewContext(string? name = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(new InactiveBranchGuardInterceptor())
            .Options;

        return new AppDbContext(options);
    }

    private static async Task<AppDbContext> SeededAsync()
    {
        var ctx = NewContext();
        ctx.Branchs.AddRange(
            new Branch { Code = "01", BranchName = "Matriz" },
            new Branch { Code = "03", BranchName = "Histórica", Inactive = true });
        await ctx.SaveChangesAsync();
        return ctx;
    }

    private static FinancialDocument Title(string branch) => new()
    {
        Key = Guid.NewGuid(),
        CardCode = "F0001",
        BranchCode = branch,
    };

    [Fact]
    public async Task New_record_on_inactive_branch_is_blocked()
    {
        await using var ctx = await SeededAsync();
        ctx.FinancialDocuments.Add(Title("03"));

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ctx.SaveChangesAsync());
        Assert.Contains("03", ex.Message);
        Assert.Contains("inativa", ex.Message);
    }

    [Fact]
    public async Task New_record_on_active_branch_is_saved()
    {
        await using var ctx = await SeededAsync();
        ctx.FinancialDocuments.Add(Title("01"));

        await ctx.SaveChangesAsync();

        Assert.Equal(1, await ctx.FinancialDocuments.CountAsync());
    }

    [Fact]
    public async Task Switching_a_record_to_an_inactive_branch_is_blocked()
    {
        await using var ctx = await SeededAsync();
        var title = Title("01");
        ctx.FinancialDocuments.Add(title);
        await ctx.SaveChangesAsync();

        title.BranchCode = "03";

        await Assert.ThrowsAsync<DefaultException>(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public async Task Record_already_on_inactive_branch_stays_editable()
    {
        await using var ctx = await SeededAsync();
        var title = Title("03");
        using (InactiveBranchGuardInterceptor.Suppress())
        {
            ctx.FinancialDocuments.Add(title);
            await ctx.SaveChangesAsync();
        }

        title.Comments = "baixa do título antigo";
        await ctx.SaveChangesAsync();

        Assert.Equal("baixa do título antigo", (await ctx.FinancialDocuments.SingleAsync()).Comments);
    }

    [Fact]
    public async Task Suppress_scope_lets_the_legacy_import_write_and_ends_with_the_scope()
    {
        await using var ctx = await SeededAsync();
        using (InactiveBranchGuardInterceptor.Suppress())
        {
            ctx.FinancialDocuments.Add(Title("03"));
            await ctx.SaveChangesAsync();
        }

        ctx.FinancialDocuments.Add(Title("03"));
        await Assert.ThrowsAsync<DefaultException>(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public async Task Branch_own_settings_are_not_blocked()
    {
        await using var ctx = await SeededAsync();
        ctx.BranchNfeSeries.Add(new BranchNfeSeries { BranchCode = "03", Series = 1, Description = "Série 1" });

        await ctx.SaveChangesAsync();
    }

    [Fact]
    public async Task Synchronous_save_is_guarded_too()
    {
        await using var ctx = await SeededAsync();
        ctx.FinancialDocuments.Add(Title("03"));

        Assert.Throws<DefaultException>(() => ctx.SaveChanges());
    }
}
