using SiagroB1.Application.Services;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Branches;

/// <summary>GAC-1226 revisão final B4: o prazo de cancelamento da NF-e da filial segue a regra do prazo da empresa.</summary>
public class BranchServiceNfeCancellationDeadlineTests
{
    private const string BelowOne = "O prazo de cancelamento deve ser de pelo menos 1 hora.";

    private static Branch NewBranch(int? hours) => new()
    {
        Code = "3", BranchName = "FILIAL", ShortName = "FIL", TaxId = "68583898000101", NfeCancellationDeadlineHours = hours,
    };

    private static BranchService Service() => new(TestDb.CreateUnitOfWork().Context, TaxTestServices.Config("SAPB1"));

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task Create_refuses_a_deadline_below_one_hour(int hours)
    {
        var e = await Assert.ThrowsAsync<DefaultException>(() => Service().CreateAsync(NewBranch(hours)));
        Assert.Equal(BelowOne, e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(48)]
    public async Task Create_accepts_no_deadline_or_one_hour_and_more(int? hours)
    {
        var saved = await Service().CreateAsync(NewBranch(hours));
        Assert.Equal(hours, saved.NfeCancellationDeadlineHours);
    }

    [Fact]
    public async Task Update_refuses_a_deadline_below_one_hour()
    {
        var service = Service();
        var branch = await service.CreateAsync(NewBranch(null));

        branch.NfeCancellationDeadlineHours = 0;

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.UpdateAsync(branch.Code, branch));
        Assert.Equal(BelowOne, e.Message);
    }
}
