using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.DTOs;
using WeaveFleet.Application.Sessions.Prompting;
using WeaveFleet.Domain.Common;

namespace WeaveFleet.Application.Tests.Sessions;

public sealed class PromptReceiptsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task APromptSentAgainUnderTheSameId_IsSentOnce_AndGetsTheFirstReceipt()
    {
        var receipts = new PromptReceipts(_time);
        var sends = 0;
        Task<Result<PromptSessionResult>> Send() { sends++; return Task.FromResult<Result<PromptSessionResult>>(new PromptSessionResult(41, "phone-q1", "msg-1")); }

        var first = await receipts.OnceAsync("s1", "phone-q1", Send);
        var again = await receipts.OnceAsync("s1", "phone-q1", Send);

        sends.ShouldBe(1);
        again.Value.ShouldBe(first.Value);
    }

    [Fact]
    public async Task ASecondSendWhileTheFirstIsOnItsWay_WaitsForIt()
    {
        var receipts = new PromptReceipts(_time);
        var gate = new TaskCompletionSource<Result<PromptSessionResult>>();
        var sends = 0;
        Task<Result<PromptSessionResult>> Send() { sends++; return gate.Task; }

        var first = receipts.OnceAsync("s1", "phone-q1", Send);
        var again = receipts.OnceAsync("s1", "phone-q1", Send);
        gate.SetResult(new PromptSessionResult(7, "phone-q1"));

        (await first).IsSuccess.ShouldBeTrue();
        (await again).Value.EventId.ShouldBe(7);
        sends.ShouldBe(1);
    }

    [Fact]
    public async Task APromptThatFailed_IsSentWhenTriedAgain()
    {
        var receipts = new PromptReceipts(_time);
        var sends = 0;
        Task<Result<PromptSessionResult>> Send() =>
            Task.FromResult<Result<PromptSessionResult>>(++sends == 1 ? FleetError.Unexpected : new PromptSessionResult(9, "phone-q1"));

        (await receipts.OnceAsync("s1", "phone-q1", Send)).IsFailure.ShouldBeTrue();
        (await receipts.OnceAsync("s1", "phone-q1", Send)).IsSuccess.ShouldBeTrue();
        sends.ShouldBe(2);
    }

    [Fact]
    public async Task TheSameIdInAnotherSession_OrAfterAnHour_IsANewPrompt()
    {
        var receipts = new PromptReceipts(_time);
        var sends = 0;
        Task<Result<PromptSessionResult>> Send() { sends++; return Task.FromResult<Result<PromptSessionResult>>(new PromptSessionResult(sends, "phone-q1")); }

        await receipts.OnceAsync("s1", "phone-q1", Send);
        await receipts.OnceAsync("s2", "phone-q1", Send);
        _time.Advance(PromptReceipts.KeepFor + TimeSpan.FromMinutes(1));
        await receipts.OnceAsync("s1", "phone-q1", Send);

        sends.ShouldBe(3);
    }
}
