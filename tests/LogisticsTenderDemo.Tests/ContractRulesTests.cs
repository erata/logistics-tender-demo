using LogisticsTenderDemo.Core;

namespace LogisticsTenderDemo.Tests;

public class ContractRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    private static Contract NewContract()
    {
        var tender = Tender.Create(Guid.NewGuid(), "Paper rolls", "Oslo", "Turin", Now.AddDays(5), Now);
        tender.Open(Now);
        var offer = tender.SubmitOffer(Guid.NewGuid(), "Carrier", 100m, 2, Now);
        tender.Award(offer);
        return Contract.CreateDraft(Guid.NewGuid(), tender, offer, Now);
    }

    [Fact]
    public void Only_a_signed_contract_is_archived_and_only_once()
    {
        var contract = NewContract();
        Assert.Throws<RuleViolationException>(() => contract.RecordArchive("contracts/a.json", Now));

        contract.Approve();
        contract.StartSignature("req-1");
        contract.ApplySignatureResult("req-1", SignatureOutcome.Completed);
        contract.RecordArchive(" contracts/a.json ", Now.AddHours(2));

        Assert.Equal("contracts/a.json", contract.ArchiveName);
        Assert.Equal(Now.AddHours(2), contract.ArchivedAtUtc);
        Assert.Throws<RuleViolationException>(() => contract.RecordArchive("contracts/b.json", Now));
    }

    [Fact]
    public void Contract_needs_the_winning_offer()
    {
        var tender = Tender.Create(Guid.NewGuid(), "Paper rolls", "Oslo", "Turin", Now.AddDays(5), Now);
        tender.Open(Now);
        var winner = tender.SubmitOffer(Guid.NewGuid(), "Carrier", 100m, 2, Now);
        var loser = tender.SubmitOffer(Guid.NewGuid(), "Carrier", 120m, 2, Now);
        Assert.Throws<RuleViolationException>(() => Contract.CreateDraft(Guid.NewGuid(), tender, winner, Now));

        tender.Award(winner);
        Assert.Throws<RuleViolationException>(() => Contract.CreateDraft(Guid.NewGuid(), tender, loser, Now));
    }

    [Fact]
    public void Only_the_documented_transitions_are_allowed()
    {
        (ContractStatus, ContractStatus)[] allowed =
        [
            (ContractStatus.Draft, ContractStatus.Approved),
            (ContractStatus.Approved, ContractStatus.SignaturePending),
            (ContractStatus.SignaturePending, ContractStatus.Signed),
            (ContractStatus.SignaturePending, ContractStatus.Failed),
            (ContractStatus.Failed, ContractStatus.SignaturePending)
        ];

        foreach (var from in Enum.GetValues<ContractStatus>())
            foreach (var to in Enum.GetValues<ContractStatus>())
                Assert.Equal(allowed.Contains((from, to)), Contract.CanMove(from, to));
    }

    [Fact]
    public void Signature_needs_approval_first() =>
        Assert.Throws<RuleViolationException>(() => NewContract().StartSignature("req-1"));

    [Fact]
    public void Failure_can_be_retried_with_a_new_request_and_key()
    {
        var contract = NewContract();
        contract.Approve();
        contract.StartSignature("req-1");
        var firstKey = contract.SignatureIdempotencyKey;
        contract.ApplySignatureResult("req-1", SignatureOutcome.Failed);

        contract.StartSignature("req-2");
        Assert.Equal(2, contract.SignatureAttempt);
        Assert.NotEqual(firstKey, contract.SignatureIdempotencyKey);

        contract.ApplySignatureResult("req-2", SignatureOutcome.Completed);
        Assert.Equal(ContractStatus.Signed, contract.Status);
    }

    [Fact]
    public void Result_for_another_request_is_rejected()
    {
        var contract = NewContract();
        contract.Approve();
        contract.StartSignature("req-1");

        Assert.Throws<RuleViolationException>(() => contract.ApplySignatureResult("req-old", SignatureOutcome.Completed));
        Assert.Equal(ContractStatus.SignaturePending, contract.Status);
    }

    [Fact]
    public void Signed_is_final()
    {
        var contract = NewContract();
        contract.Approve();
        contract.StartSignature("req-1");
        contract.ApplySignatureResult("req-1", SignatureOutcome.Completed);

        Assert.Throws<RuleViolationException>(() => contract.ApplySignatureResult("req-1", SignatureOutcome.Failed));
        Assert.Throws<RuleViolationException>(() => contract.StartSignature("req-2"));
    }
}
