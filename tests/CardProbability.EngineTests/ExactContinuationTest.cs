using CardProbability.EngineTests.Fixtures;

namespace CardProbability.EngineTests;

[TestFixture]
public sealed class ExactContinuationTest {
    // These allowances cross a discard charge in the exhaustive symbolic and
    // ordered physical counters. The last case has three active reveal copies.
    [TestCase("masked", true, 1_645)]
    [TestCase("shared-observers", false, 6_820)]
    [TestCase("removal", false, 5_110)]
    public void HandoffsPreserveEveryPhysicalRowAndChargeThePrefixOnce(string scenario, bool ranked, long duringReveal) {
        EngineCase fixture = scenario == "masked"
            ? SymbolicRevealTest.MaskedCase(ranked)
            : RandomDiscardRevealTest.SmallCase(scenario, ranked);
        CalculationOptions Options(long limit, bool allow) => new(
            CalculationMode.Fast,
            new(WorkUnits: limit),
            fixture.Options.ActivationOrder,
            fixture.Options.PriorityEntryIds
        ) { ContinueExactOnWorkLimit = allow };

        CalculationResult exact = CalculationEngine.Calculate(fixture.Request, fixture.Options);
        Assert.That(exact.Status, Is.EqualTo(CalculationStatus.Completed), exact.Detail);
        RevealSequenceOracle.Rational[] truth = RevealSequenceOracle.Count(fixture);
        ProbabilityValue[] rows = [exact.Total!, .. exact.Goals.Select(goal => goal.Value), .. exact.Groups.Select(group => group.Value)];
        Assert.That(rows, Has.Length.EqualTo(truth.Length));
        for (int row = 0; row < truth.Length; row++) {
            RationalProbability expected = new(truth[row].Numerator.ToString(), truth[row].Denominator.ToString());
            Assert.That(rows[row].Primary, Is.EqualTo(expected));
            Assert.That(rows[row].Certified, Is.EqualTo(new CertifiedInterval(expected, expected)));
        }

        long work = exact.Metrics.WorkSpent;
        CalculationResult uninterrupted = CalculationEngine.Calculate(fixture.Request, Options(work, true));
        Assert.That(uninterrupted.Status, Is.EqualTo(CalculationStatus.Completed));
        Assert.That(uninterrupted.Metrics, Is.EqualTo(exact.Metrics with { RemainingWork = 0 }));
        foreach (long limit in new[] { duringReveal, work / 2, work - 1 }) {
            CalculationResult stopped = CalculationEngine.Calculate(fixture.Request, Options(limit, false));
            AssertFailure(stopped, CalculationStatus.WorkLimit);
            Assert.That(stopped.Metrics.WorkAtExactContinuation, Is.Null);
            Assert.That(stopped.Metrics.RemainingWork, Is.EqualTo(limit - stopped.Metrics.WorkSpent));

            CalculationResult continued = CalculationEngine.Calculate(fixture.Request, Options(limit, true));
            Assert.That(continued.Status, Is.EqualTo(CalculationStatus.Completed), continued.Detail);
            Assert.That(continued.Mode, Is.EqualTo(CalculationMode.Fast));
            Assert.That(continued.Accuracy, Is.EqualTo(ProbabilityAccuracy.Exact));
            Assert.That(continued.Certification, Is.EqualTo(uninterrupted.Certification));
            Assert.That(continued.Total, Is.EqualTo(exact.Total));
            Assert.That(continued.Goals, Is.EqualTo(exact.Goals));
            Assert.That(continued.Groups, Is.EqualTo(exact.Groups));
            Assert.That(continued.Metrics, Is.EqualTo(exact.Metrics with { WorkAtExactContinuation = stopped.Metrics.WorkSpent }));
        }
    }

    [Test]
    public async Task ConcurrentUnionCallsShareTheRequestAndPolicyButOnlyOneMayContinue() {
        CalculationRequest request = SymbolicRevealTest.MaskedCase().Request;
        CalculationResult exact = CalculationEngine.CalculateUnion(request);
        ExecutionPolicy policy = new(1_635);
        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CalculationResult> bounded = Count(new(CalculationMode.Fast, policy));
        Task<CalculationResult> optedIn = Count(new(CalculationMode.Fast, policy) { ContinueExactOnWorkLimit = true });
        start.SetResult();
        await Task.WhenAll(bounded, optedIn);

        CalculationResult stopped = await bounded;
        CalculationResult continued = await optedIn;
        AssertFailure(stopped, CalculationStatus.WorkLimit);
        Assert.That(continued.Status, Is.EqualTo(CalculationStatus.Completed), continued.Detail);
        Assert.That(continued.Goals, Is.Empty);
        Assert.That(continued.Groups, Is.Empty);
        Assert.That(continued.Total, Is.EqualTo(exact.Total));
        Assert.That(continued.Metrics.WorkAtExactContinuation, Is.EqualTo(stopped.Metrics.WorkSpent));
        Assert.That(continued.Metrics.WorkSpent, Is.EqualTo(exact.Metrics.WorkSpent));

        async Task<CalculationResult> Count(CalculationOptions options) {
            await start.Task.ConfigureAwait(false);
            return CalculationEngine.CalculateUnion(request, options);
        }
    }

    [TestCase(20, 262_144)]
    [TestCase(32_768, 512)]
    public void ContinuationRetainsBothStorageLimits(long entries, long cells) {
        CalculationRequest request = SymbolicRevealTest.MaskedCase().Request;
        ExecutionPolicy policy = new(EntryLimit: entries, CellLimit: cells);
        CalculationResult exact = CalculationEngine.Calculate(request, new(policy: policy));
        CalculationResult continued = CalculationEngine.Calculate(request, new(CalculationMode.Fast, policy with { WorkUnits = 200 }) {
            ContinueExactOnWorkLimit = true
        });

        AssertFailure(exact, CalculationStatus.StorageLimit);
        AssertFailure(continued, CalculationStatus.StorageLimit);
        Assert.That(continued.Metrics.WorkAtExactContinuation, Is.Not.Null);
        Assert.That(continued.Metrics with { WorkAtExactContinuation = null }, Is.EqualTo(exact.Metrics));
    }

    [Test]
    public void OptInCannotLiftAnUnrelatedWorkLimit() {
        CalculationRequest request = SymbolicRevealTest.MaskedCase().Request;
        Check(request, CalculationMode.Fast, 1);
        Check(request, CalculationMode.Exact, 1_000);
        Check(request, CalculationMode.OptimisticSearchProjection, 1_000);
        Check(RandomDiscardRevealTest.SmallCase("growth").Request, CalculationMode.Fast, 1_000);
        Check(FrozenRevealCase.Load("heavy-40").Create(CalculationMode.Fast).Request, CalculationMode.Fast, 100_000);
        Check(SearchCertificateFixtures.Fixtures().First(item => item.Name.Contains("hidden-2")).Request, CalculationMode.Fast, 200);

        static void Check(CalculationRequest request, CalculationMode mode, long work) {
            CalculationResult limited = CalculationEngine.Calculate(request, new(mode, new(work)) { ContinueExactOnWorkLimit = true });
            AssertFailure(limited, CalculationStatus.WorkLimit);
            Assert.That(limited.Metrics.WorkAtExactContinuation, Is.Null);
            Assert.That(limited.Metrics.RemainingWork, Is.EqualTo(work - limited.Metrics.WorkSpent));
        }
    }

    private static void AssertFailure(CalculationResult result, CalculationStatus status) {
        Assert.That(result.Status, Is.EqualTo(status), result.Detail);
        Assert.That(result.IsTerminal, Is.True);
        Assert.That(result.Accuracy, Is.Null);
        Assert.That(result.Total, Is.Null);
        Assert.That(result.Goals, Is.Empty);
        Assert.That(result.Groups, Is.Empty);
    }
}
