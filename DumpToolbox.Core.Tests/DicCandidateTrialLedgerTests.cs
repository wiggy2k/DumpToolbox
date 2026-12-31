namespace DumpToolbox.Core.Tests;

public sealed class DicCandidateTrialLedgerTests
{
    [Fact]
    public void EquivalentBytesAreSkippedRegardlessOfArrayIdentityOrOrdering()
    {
        var ledger = new DicCandidateTrialLedger();
        Assert.True(ledger.TryEnter("native", [new(20, [0, 0], [1, 2]), new(4, [0], [3])]));
        Assert.False(ledger.TryEnter("native", [new(4, [0], [3]), new(20, [0, 0], [1, 2]), new(99, [8], [8])]));
        Assert.Equal(1, ledger.Skipped);
    }

    [Fact]
    public void DifferentOriginalReplacementOffsetAndProtectionRemainIndependent()
    {
        var ledger = new DicCandidateTrialLedger();
        Assert.True(ledger.TryEnter("native", [new(4, [0], [1])]));
        Assert.True(ledger.TryEnter("native", [new(4, [2], [1])]));
        Assert.True(ledger.TryEnter("native", [new(4, [0], [2])]));
        Assert.True(ledger.TryEnter("native", [new(5, [0], [1])]));
        Assert.True(ledger.TryEnter("captured", [new(4, [0], [1])]));
        Assert.Equal(0, ledger.Skipped);
    }

    [Fact]
    public void CapacityNeverRejectsAnUnseenTrial()
    {
        var ledger = new DicCandidateTrialLedger(1);
        Assert.True(ledger.TryEnter("a", []));
        Assert.False(ledger.TryEnter("a", []));
        Assert.True(ledger.TryEnter("b", []));
        Assert.True(ledger.TryEnter("b", []));
    }

    [Fact]
    public void ASeparateRunDoesNotInheritNegativeResults()
    {
        Assert.True(new DicCandidateTrialLedger().TryEnter("native", [new(4, [0], [1])]));
        Assert.True(new DicCandidateTrialLedger().TryEnter("native", [new(4, [0], [1])]));
    }
}
