using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NetInterpolation;

namespace NetInterpolation.Tests
{
    public struct TestSnapshot : ISnapshot
    {
        public double RemoteTime { get; set; }
        public double LocalTime { get; set; }
        public float X { get; set; }

        public TestSnapshot(double remoteTime, double localTime, float x = 0f)
        {
            RemoteTime = remoteTime;
            LocalTime = localTime;
            X = x;
        }
    }

    [TestClass]
    public class TimeSyncEMATests
    {
        [TestMethod]
        public void InitialSampleSetsOffsetImmediately()
        {
            var sync = new TimeSyncEMA();
            Assert.IsFalse(sync.IsInitialized);
            Assert.AreEqual(0.0, sync.SmoothOffset);

            sync.Update(100.0, 10.0);
            Assert.IsTrue(sync.IsInitialized);
            Assert.AreEqual(90.0, sync.SmoothOffset, 1e-9);
        }

        [TestMethod]
        public void SmoothsConsecutiveSamples()
        {
            var sync = new TimeSyncEMA(0.1d);
            sync.Update(100.0, 10.0); // offset = 90.0

            sync.Update(101.0, 10.5); // offset = 90.5
            // Expected: 90.0 + 0.1 * (90.5 - 90.0) = 90.05
            Assert.AreEqual(90.05, sync.SmoothOffset, 1e-9);
        }

        [TestMethod]
        public void SteadyStateWithLargeTimestampHasZeroDrift()
        {
            var sync = new TimeSyncEMA();
            // Large timestamp representative of real server uptime or epoch
            double serverBase = 1_700_000_000.0;
            double localBase = 100_000.0;
            double expectedOffset = serverBase - localBase;

            sync.Update(serverBase, localBase);

            // Feed 10,000 identical offset samples
            for (int i = 1; i <= 10000; i++)
            {
                sync.Update(serverBase + (i * 0.05), localBase + (i * 0.05));
            }

            // Must match exactly without float accumulation drift
            Assert.AreEqual(expectedOffset, sync.SmoothOffset, 1e-6);
        }

        [TestMethod]
        public void ResetClearsState()
        {
            var sync = new TimeSyncEMA(0.2d);
            sync.Update(50.0, 10.0);
            Assert.IsTrue(sync.IsInitialized);

            sync.Reset();
            Assert.IsFalse(sync.IsInitialized);
            Assert.AreEqual(0.0, sync.SmoothOffset);
            Assert.AreEqual(0.2d, sync.Alpha);
        }

        [TestMethod]
        public void IgnoresNonFiniteSamples()
        {
            var sync = new TimeSyncEMA(0.1d);

            sync.Update(double.NaN, 1.0);
            sync.Update(1.0, double.PositiveInfinity);
            Assert.IsFalse(sync.IsInitialized);
            Assert.AreEqual(0.0, sync.SmoothOffset);

            sync.Update(100.0, 10.0);
            Assert.AreEqual(90.0, sync.SmoothOffset, 1e-9);

            sync.Update(double.NaN, 10.05);
            sync.Update(100.1, double.NegativeInfinity);
            Assert.AreEqual(90.0, sync.SmoothOffset, 1e-9);
        }
    }

    [TestClass]
    public class AdaptiveJitterBufferTests
    {
        [TestMethod]
        public void DefaultsAreValid()
        {
            var jitter = new AdaptiveJitterBuffer();
            Assert.AreEqual(AdaptiveJitterBuffer.DefaultBaseDelay, jitter.BaseDelay);
            Assert.AreEqual(AdaptiveJitterBuffer.DefaultMaxDelay, jitter.MaxDelay);
            Assert.AreEqual(AdaptiveJitterBuffer.DefaultBaseDelay, jitter.CurrentDelay);
            Assert.AreEqual(0.0, jitter.CurrentJitter);
        }

        [TestMethod]
        public void ExpandsRapidlyOnSpike()
        {
            var jitter = new AdaptiveJitterBuffer(0.05d, 0.25d);

            // Large delay spike: interval was 0.15s instead of expected 0.05s (0.1s variance)
            jitter.Update(0.15d, 0.05d);

            // Alpha for expansion is 0.2: jitter should increase by 0.2 * 0.1 = 0.02
            Assert.AreEqual(0.02, jitter.CurrentJitter, 1e-6);
            Assert.AreEqual(0.07, jitter.CurrentDelay, 1e-6);
        }

        [TestMethod]
        public void ContractsSlowlyOnStableArrivals()
        {
            var jitter = new AdaptiveJitterBuffer(0.05d, 0.25d);
            jitter.Update(0.25d, 0.05d); // spike to ~0.04 jitter
            double jitterAfterSpike = jitter.CurrentJitter;

            // Stable arrival: variance = 0
            jitter.Update(0.05d, 0.05d);

            // Alpha for recovery is 0.01: jitter shrinks slowly
            double expectedJitter = jitterAfterSpike + (0.01 * (0.0 - jitterAfterSpike));
            Assert.AreEqual(expectedJitter, jitter.CurrentJitter, 1e-6);
            Assert.IsTrue(jitter.CurrentJitter < jitterAfterSpike);
        }

        [TestMethod]
        public void ClampsToMaxDelay()
        {
            var jitter = new AdaptiveJitterBuffer(0.05d, 0.20d);

            // Continuous massive spikes
            for (int i = 0; i < 100; i++)
            {
                jitter.Update(1.0, 0.05);
            }

            Assert.AreEqual(0.20d, jitter.CurrentDelay, 1e-6);
        }

        [TestMethod]
        public void ResetClearsJitter()
        {
            var jitter = new AdaptiveJitterBuffer(0.03d, 0.15d);
            jitter.Update(0.5, 0.05);
            Assert.IsTrue(jitter.CurrentJitter > 0);

            jitter.Reset();
            Assert.AreEqual(0.0, jitter.CurrentJitter);
            Assert.AreEqual(0.03d, jitter.BaseDelay);
            Assert.AreEqual(0.15d, jitter.MaxDelay);
        }

        [TestMethod]
        public void DoesNotWindUpPastMaxDelayHeadroom()
        {
            var jitter = new AdaptiveJitterBuffer(0.05d, 0.25d);

            // Simulate a 5-second stall that would otherwise wind _currentJitter up to ~1.0s
            jitter.Update(5.05d, 0.05d);

            Assert.AreEqual(0.20d, jitter.CurrentJitter, 1e-6);
            Assert.AreEqual(0.25d, jitter.CurrentDelay, 1e-6);

            // Next clean packet must begin shrinking CurrentDelay immediately instead of staying stuck at MaxDelay
            jitter.Update(0.05d, 0.05d);
            Assert.IsTrue(jitter.CurrentDelay < 0.25d);
        }

        [TestMethod]
        public void IgnoresNonFiniteDeltas()
        {
            var jitter = new AdaptiveJitterBuffer(0.05d, 0.25d);
            jitter.Update(0.15d, 0.05d);
            double expected = jitter.CurrentJitter;

            jitter.Update(double.NaN, 0.05d);
            jitter.Update(0.05d, double.PositiveInfinity);

            Assert.AreEqual(expected, jitter.CurrentJitter, 1e-9);
            Assert.IsFalse(double.IsNaN(jitter.CurrentDelay));
        }
    }

    [TestClass]
    public class SnapshotterTests
    {
        [TestMethod]
        public void ConstructorValidatesCapacityPowerOfTwo()
        {
            Assert.ThrowsException<ArgumentException>(() => new Snapshotter<TestSnapshot>(15));
            Assert.ThrowsException<ArgumentException>(() => new Snapshotter<TestSnapshot>(0));
            Assert.ThrowsException<ArgumentException>(() => new Snapshotter<TestSnapshot>(1));

            var s16 = new Snapshotter<TestSnapshot>(16);
            Assert.AreEqual(16, s16.Capacity);

            var s32 = new Snapshotter<TestSnapshot>(32);
            Assert.AreEqual(32, s32.Capacity);

            var s64 = new Snapshotter<TestSnapshot>(64);
            Assert.AreEqual(64, s64.Capacity);
        }

        [TestMethod]
        public void EmptyAndSingleSnapshotReturnStale()
        {
            var s = new Snapshotter<TestSnapshot>();
            Assert.IsTrue(s.IsEmpty);
            Assert.AreEqual(0, s.Count);

            var state = s.GetInterpolationIndices(1.0, out int from, out int to, out float t);
            Assert.AreEqual(EBufferState.Stale, state);
            Assert.AreEqual(-1, from);
            Assert.AreEqual(-1, to);

            s.AddSnapshot(new TestSnapshot(1.0, 1.0, 10f));
            Assert.AreEqual(1, s.Count);
            Assert.IsFalse(s.IsEmpty);

            state = s.GetInterpolationIndices(1.0, out from, out to, out t);
            Assert.AreEqual(EBufferState.Stale, state);
        }

        [TestMethod]
        public void DropsOutOfOrderAndDuplicatePackets()
        {
            var s = new Snapshotter<TestSnapshot>();
            s.AddSnapshot(new TestSnapshot(10.0, 1.0));
            s.AddSnapshot(new TestSnapshot(10.0, 1.05)); // Duplicate RemoteTime
            Assert.AreEqual(1, s.Count);

            s.AddSnapshot(new TestSnapshot(9.5, 1.06)); // Older RemoteTime
            Assert.AreEqual(1, s.Count);

            s.AddSnapshot(new TestSnapshot(10.1, 1.1)); // Valid newer
            Assert.AreEqual(2, s.Count);
        }

        [TestMethod]
        public void CorrectlyInterpolatesBetweenSnapshots()
        {
            // Set baseDelay = 0.05, maxDelay = 0.25
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);

            // Add snapshots spaced by 0.05s
            // ServerTime: 10.00, 10.05, 10.10, 10.15
            // LocalTime:   1.00,  1.05,  1.10,  1.15 (offset = 9.0)
            s.AddSnapshot(new TestSnapshot(10.00, 1.00, 0f));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05, 10f));
            s.AddSnapshot(new TestSnapshot(10.10, 1.10, 20f));
            s.AddSnapshot(new TestSnapshot(10.15, 1.15, 30f));

            // With smoothOffset = 9.0 and currentDelay = 0.05:
            // renderTime = localTime + 9.0 - 0.05 = localTime + 8.95
            // To render at ServerTime = 10.075 (midway between 10.05 and 10.10):
            // localTime = 10.075 - 8.95 = 1.125
            var state = s.GetInterpolationIndices(1.125, out int from, out int to, out float t);

            Assert.AreEqual(EBufferState.Interpolating, state);
            Assert.AreEqual(10.05, s.GetSnapshot(from).RemoteTime, 1e-6);
            Assert.AreEqual(10.10, s.GetSnapshot(to).RemoteTime, 1e-6);
            Assert.AreEqual(0.5f, t, 1e-4f);
        }

        [TestMethod]
        public void ExactOldestBoundarySnapshotInterpolatesWithZeroT()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);
            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            // renderTime = localTime + 9.0 - 0.05 = localTime + 8.95
            // To render exactly at oldest snapshot (10.00):
            // localTime = 10.00 - 8.95 = 1.05
            var state = s.GetInterpolationIndices(1.05, out int from, out int to, out float t);

            Assert.AreEqual(EBufferState.Interpolating, state);
            Assert.AreEqual(10.00, s.GetSnapshot(from).RemoteTime, 1e-6);
            Assert.AreEqual(10.05, s.GetSnapshot(to).RemoteTime, 1e-6);
            Assert.AreEqual(0.0f, t, 1e-6f);
        }

        [TestMethod]
        public void ExactNewestBoundarySnapshotInterpolatesWithOneT()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);
            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            // To render exactly at newest snapshot (10.05):
            // localTime = 10.05 - 8.95 = 1.10
            var state = s.GetInterpolationIndices(1.10, out int from, out int to, out float t);

            Assert.AreEqual(EBufferState.Interpolating, state);
            Assert.AreEqual(10.00, s.GetSnapshot(from).RemoteTime, 1e-6);
            Assert.AreEqual(10.05, s.GetSnapshot(to).RemoteTime, 1e-6);
            Assert.AreEqual(1.0f, t, 1e-6f);
        }

        [TestMethod]
        public void RenderTimeOlderThanBufferReturnsStale()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);
            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            // Older than 10.00 (e.g. renderTime = 9.90 -> localTime = 9.90 - 8.95 = 0.95)
            var state = s.GetInterpolationIndices(0.95, out int from, out int to, out float t);
            Assert.AreEqual(EBufferState.Stale, state);
        }

        [TestMethod]
        public void ExtrapolatesWhenRenderTimeExceedsNewestSnapshot()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25, maxExtrapolationTime: 0.1);
            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            // renderTime = 10.08 (0.03s beyond newest 10.05) -> localTime = 10.08 - 8.95 = 1.13
            var state = s.GetInterpolationIndices(1.13, out int from, out int to, out float t);

            Assert.AreEqual(EBufferState.Extrapolating, state);
            Assert.AreEqual(s.NewestIndex, from);
            Assert.AreEqual(0.03f, t, 1e-3f);
        }

        [TestMethod]
        public void StaleWhenExtrapolationExceedsMaxTime()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25, maxExtrapolationTime: 0.1);
            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            // renderTime = 10.20 (0.15s beyond newest 10.05, which is > 0.1s maxExtrapolation)
            // localTime = 10.20 - 8.95 = 1.25
            var state = s.GetInterpolationIndices(1.25, out int from, out int to, out float t);
            Assert.AreEqual(EBufferState.Stale, state);
        }

        [TestMethod]
        public void CircularBufferWrapAroundMaintainsAccuracy()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);

            // Add 1,000 snapshots to wrap the 32-element ring buffer many times
            double tick = 0.05;
            for (int i = 0; i < 1000; i++)
            {
                s.AddSnapshot(new TestSnapshot(100.0 + (i * tick), 10.0 + (i * tick), i));
            }

            Assert.AreEqual(32, s.Count);

            // Newest packet is i = 999: RemoteTime = 100.0 + 999 * 0.05 = 149.95
            // Oldest buffered packet is i = 968: RemoteTime = 100.0 + 968 * 0.05 = 148.40
            Assert.AreEqual(149.95, s.GetSnapshot(s.NewestIndex).RemoteTime, 1e-6);
            Assert.AreEqual(148.40, s.GetSnapshot(s.OldestIndex).RemoteTime, 1e-6);

            // Sample in the middle of the active window (e.g. packet 980 to 981: 149.00 to 149.05)
            // Target renderTime = 149.025 (t = 0.5)
            // offset is 90.0, currentDelay is 0.05 -> renderTime = localTime + 89.95
            // localTime = 149.025 - 89.95 = 59.075
            var state = s.GetInterpolationIndices(59.075, out int from, out int to, out float t);

            Assert.AreEqual(EBufferState.Interpolating, state);
            Assert.AreEqual(149.00, s.GetSnapshot(from).RemoteTime, 1e-6);
            Assert.AreEqual(149.05, s.GetSnapshot(to).RemoteTime, 1e-6);
            Assert.AreEqual(0.5f, t, 1e-4f);
        }

        [TestMethod]
        public void ZeroAllocationsDuringSteadyStateInterpolation()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);
            for (int i = 0; i < 32; i++)
            {
                s.AddSnapshot(new TestSnapshot(10.0 + (i * 0.05), 1.0 + (i * 0.05)));
            }

            // Warm up
            s.GetInterpolationIndices(1.80, out int from, out int to, out float t);

            long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();

            // Run 1000 operations
            for (int i = 0; i < 1000; i++)
            {
                s.GetInterpolationIndices(1.80, out from, out to, out t);
                ref readonly var snap = ref s.GetSnapshot(from);
                _ = snap.RemoteTime;
            }

            long afterAlloc = GC.GetAllocatedBytesForCurrentThread();
            Assert.AreEqual(0, afterAlloc - beforeAlloc, "Expected zero memory allocations during interpolation queries.");
        }

        [TestMethod]
        public void ZeroAllocationsDuringAddSnapshot()
        {
            var s = new Snapshotter<TestSnapshot>(32);
            var snap = new TestSnapshot(10.0, 1.0);
            s.AddSnapshot(in snap);

            long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();

            for (int i = 1; i <= 1000; i++)
            {
                var next = new TestSnapshot(10.0 + (i * 0.05), 1.0 + (i * 0.05));
                s.AddSnapshot(in next);
            }

            long afterAlloc = GC.GetAllocatedBytesForCurrentThread();
            Assert.AreEqual(0, afterAlloc - beforeAlloc, "Expected zero memory allocations during AddSnapshot.");
        }

        [TestMethod]
        public void ClearResetsAllBuffersAndSyncState()
        {
            var s = new Snapshotter<TestSnapshot>(32);
            s.AddSnapshot(new TestSnapshot(10.0, 1.0));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            Assert.AreEqual(2, s.Count);
            Assert.IsFalse(s.IsEmpty);
            Assert.IsTrue(s.SmoothOffset > 0);

            s.Clear();

            Assert.AreEqual(0, s.Count);
            Assert.IsTrue(s.IsEmpty);
            Assert.AreEqual(0.0, s.SmoothOffset);
            Assert.AreEqual(0.0, s.CurrentJitter);
            Assert.AreEqual(32, s.Capacity);
        }

        [TestMethod]
        public void ConstructorRejectsInvalidMaxExtrapolationTime()
        {
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => new Snapshotter<TestSnapshot>(32, maxExtrapolationTime: -0.01));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => new Snapshotter<TestSnapshot>(32, maxExtrapolationTime: double.NaN));
        }

        [TestMethod]
        public void DropsNonFiniteSnapshots()
        {
            var s = new Snapshotter<TestSnapshot>(32);

            // Bad first packets must not initialize or poison the buffer
            s.AddSnapshot(new TestSnapshot(double.NaN, 1.0));
            s.AddSnapshot(new TestSnapshot(10.0, double.PositiveInfinity));
            Assert.AreEqual(0, s.Count);

            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(double.NaN, 1.05));
            s.AddSnapshot(new TestSnapshot(10.05, double.NaN));
            s.AddSnapshot(new TestSnapshot(double.PositiveInfinity, 1.05));
            Assert.AreEqual(1, s.Count);

            s.AddSnapshot(new TestSnapshot(10.05, 1.05));
            Assert.AreEqual(2, s.Count);
            Assert.AreEqual(9.0, s.SmoothOffset, 1e-9);
            Assert.AreEqual(0.0, s.CurrentJitter, 1e-9);
        }

        [TestMethod]
        public void NonFiniteLocalTimeReturnsStale()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);
            s.AddSnapshot(new TestSnapshot(10.00, 1.00));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05));

            Assert.AreEqual(EBufferState.Stale, s.GetInterpolationIndices(double.NaN, out _, out _, out _));
            Assert.AreEqual(EBufferState.Stale, s.GetInterpolationIndices(double.PositiveInfinity, out _, out _, out _));
            Assert.AreEqual(EBufferState.Stale, s.GetInterpolationIndices(double.NegativeInfinity, out _, out _, out _));
        }

        [TestMethod]
        public void RenderTimeNeverStepsBackwardsOnJitterSpike()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);

            // Steady stream: offset = 9.0, delay = 0.05 -> renderTime = localTime + 8.95
            s.AddSnapshot(new TestSnapshot(10.00, 1.00, 0f));
            s.AddSnapshot(new TestSnapshot(10.05, 1.05, 10f));
            s.AddSnapshot(new TestSnapshot(10.10, 1.10, 20f));
            s.AddSnapshot(new TestSnapshot(10.15, 1.15, 30f));

            // Frame 1 at localTime = 1.17 -> renderTime = 10.12 (between 10.10 and 10.15, t = 0.4)
            var state1 = s.GetInterpolationIndices(1.17, out int from1, out int to1, out float t1);
            Assert.AreEqual(EBufferState.Interpolating, state1);
            double sampledTime1 = s.GetSnapshot(from1).RemoteTime + ((s.GetSnapshot(to1).RemoteTime - s.GetSnapshot(from1).RemoteTime) * t1);

            // Late packet arrives 150ms late: lowers SmoothOffset and increases CurrentDelay
            s.AddSnapshot(new TestSnapshot(10.20, 1.35, 40f));

            // Frame 2 one 60fps tick later: raw renderTime would drop below sampledTime1 without monotonic clamping
            var state2 = s.GetInterpolationIndices(1.186, out int from2, out int to2, out float t2);
            Assert.AreEqual(EBufferState.Interpolating, state2);
            double sampledTime2 = s.GetSnapshot(from2).RemoteTime + ((s.GetSnapshot(to2).RemoteTime - s.GetSnapshot(from2).RemoteTime) * t2);

            Assert.IsTrue(sampledTime2 >= sampledTime1 - 1e-5, $"Expected renderTime not to step backwards ({sampledTime2} < {sampledTime1}).");

            // Once localTime advances past the extra delay (1.25 + 8.985 - 0.08 = 10.155), playback resumes moving forward
            var state3 = s.GetInterpolationIndices(1.25, out int from3, out int to3, out float t3);
            Assert.AreEqual(EBufferState.Interpolating, state3);
            double sampledTime3 = s.GetSnapshot(from3).RemoteTime + ((s.GetSnapshot(to3).RemoteTime - s.GetSnapshot(from3).RemoteTime) * t3);
            Assert.IsTrue(sampledTime3 > sampledTime2);
        }

        [TestMethod]
        public void ClearResetsMonotonicRenderTime()
        {
            var s = new Snapshotter<TestSnapshot>(32, baseDelay: 0.05, maxDelay: 0.25);
            s.AddSnapshot(new TestSnapshot(100.00, 10.00));
            s.AddSnapshot(new TestSnapshot(100.05, 10.05));

            Assert.AreEqual(EBufferState.Interpolating, s.GetInterpolationIndices(10.075, out _, out _, out _));

            s.Clear();

            // Re-populate with lower timestamps (e.g., new raid/session)
            s.AddSnapshot(new TestSnapshot(1.00, 0.00));
            s.AddSnapshot(new TestSnapshot(1.05, 0.05));

            var state = s.GetInterpolationIndices(0.075, out int from, out int to, out float t);
            Assert.AreEqual(EBufferState.Interpolating, state);
            Assert.AreEqual(1.00, s.GetSnapshot(from).RemoteTime, 1e-6);
            Assert.AreEqual(1.05, s.GetSnapshot(to).RemoteTime, 1e-6);
            Assert.AreEqual(0.5f, t, 1e-4f);
        }
    }
}
