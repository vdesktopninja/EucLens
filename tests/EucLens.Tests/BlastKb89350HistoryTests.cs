using EucLens.Core;
using EucLens.Diagnostics;
using Xunit;

namespace EucLens.Tests;

/// <summary>
/// KB 89350 units and the TCP packet-loss caveat, including recordings that still store the older labels.
/// The recording schema stays euclens.recording/1; files are not rewritten.
/// </summary>
public sealed class BlastKb89350HistoryTests
{
    private static SessionSnapshot Sample(int i, bool tcp, double loss, double jitter, string jitterUnit = BlastSessionTransport.LegacyUnverifiedUnit)
    {
        var s = HistoryFixture.Sample(i, loss: loss);
        var time = s.Timestamp;
        Metric Bytes(double value) => new(value, "bytes", null, "counter", time, (long)value, MetricStatus.Available, null, MetricScope.Session);
        var blast = new Dictionary<string, Metric>(s.BlastMetrics!)
        {
            ["udpReceivedBytes"] = Bytes(tcp ? 0 : 5000),
            ["udpTransmittedBytes"] = Bytes(tcp ? 0 : 1000),
            ["tcpReceivedBytes"] = Bytes(tcp ? 8000 : 100),
            ["tcpTransmittedBytes"] = Bytes(tcp ? 2000 : 50),
            ["jitter"] = new(jitter, jitterUnit, null, @"\Horizon Blast Session Counters(Session ID: 3; x)\Jitter (Uplink)", time, (long)jitter, MetricStatus.Available, null, MetricScope.Session),
            ["packetLoss"] = new(loss, "%", null, @"\Horizon Blast Session Counters(Session ID: 3; x)\Packet Loss (Uplink)", time, (long)loss, MetricStatus.Available, null, MetricScope.Session),
            ["estimatedBandwidth"] = new(4000, BlastSessionTransport.LegacyUnverifiedUnit, null, "estimated", time, 4000, MetricStatus.Available, null, MetricScope.Session),
        };
        return s with
        {
            BlastMetrics = blast,
            Connection = s.Connection with { PacketLoss = Metric.Available(loss, "%") },
        };
    }

    [Fact]
    public async Task ATcpRecordingKeepsTheStoredZeroAndAnalysisDoesNotCallItHealthy()
    {
        Assert.Equal("euclens.recording/1", RecordingFormat.Schema);
        var rec = await HistoryFixture.RecordAsync(80, i => Sample(i, tcp: true, loss: 0, jitter: 4));

        var stored = RecordingFormat.ReadSamples(rec.Storage, HistoryFixture.PartPaths(rec.Storage, rec.ShortId)).First();
        Assert.Equal(0, stored.Connection.PacketLoss.Value);
        Assert.Equal(MetricStatus.Available, stored.Connection.PacketLoss.Status);
        Assert.Equal(BlastSessionTransport.LegacyUnverifiedUnit, stored.BlastMetrics!["jitter"].Unit);

        var history = HistoryFixture.Load(rec.Storage, rec.ShortId);
        var loss = history.Channel("packetLoss")!;
        Assert.Equal(0, loss.Valid);
        Assert.Contains("not assessed over TCP", loss.UnavailableReason);
        Assert.Equal("ms", history.Channel("jitter")!.Unit);
        Assert.True(history.Channel("jitter")!.UnitVerified);
        Assert.Equal(4, history.Statistics("jitter", history.FirstSample, history.LastSample).Minimum);
        Assert.Equal("Kbps", history.Channel("estimatedBandwidth")!.Unit);

        var analysis = AnomalyDetectionEngine.Analyze(history);
        foreach (var id in new[] { "conn.loss.sustained", "conn.loss.burst" })
        {
            var rule = Assert.Single(analysis.Rules, r => r.RuleId == id);
            Assert.Equal(RuleState.InsufficientData, rule.State);
            Assert.Equal(AnalysisStatus.InsufficientData, rule.Status);
            Assert.Contains("not assessed over TCP", rule.Reason);
        }
        Assert.DoesNotContain(analysis.Observations, o => o.RuleId.StartsWith("conn.loss", StringComparison.Ordinal));
        Assert.Equal(RuleState.Evaluated, Assert.Single(analysis.Rules, r => r.RuleId == "conn.jitter.high").State);
        Assert.DoesNotContain(analysis.Observations, o => o.RuleId == "conn.jitter.high");
        var coverage = Assert.Single(analysis.Coverage, c => c.ChannelId == "packetLoss");
        Assert.Contains("not assessed over TCP", coverage.Reason);
    }

    [Fact]
    public async Task UdpZeroLossIsEvaluatedAndHighJitterIsReportedInMilliseconds()
    {
        var rec = await HistoryFixture.RecordAsync(80, i => Sample(i, tcp: false, loss: i is >= 20 and < 55 ? 4 : 0, jitter: i is >= 10 and < 50 ? 40 : 5, jitterUnit: "ms"));
        var analysis = AnomalyDetectionEngine.Analyze(HistoryFixture.Load(rec.Storage, rec.ShortId));

        Assert.Equal(RuleState.Evaluated, Assert.Single(analysis.Rules, r => r.RuleId == "conn.loss.sustained").State);
        var sustained = Assert.Single(analysis.Observations, o => o.RuleId == "conn.loss.sustained");
        Assert.Equal("%", sustained.Primary.Unit);
        Assert.Equal(4, sustained.Primary.Maximum);
        Assert.DoesNotContain("not assessed over TCP", sustained.Explanation);

        var jitter = Assert.Single(analysis.Observations, o => o.RuleId == "conn.jitter.high");
        Assert.Equal("ms", jitter.Primary.Unit);
        Assert.Equal(40, jitter.Primary.Maximum);
        Assert.Equal(Severity.Warning, jitter.Severity);
        Assert.Contains("milliseconds", string.Join(" ", jitter.Limitations));
    }

    [Fact]
    public async Task TcpLossAboveZeroIsStillNotAssessed()
    {
        var rec = await HistoryFixture.RecordAsync(40, i => Sample(i, tcp: true, loss: 6, jitter: 2));
        var analysis = AnomalyDetectionEngine.Analyze(HistoryFixture.Load(rec.Storage, rec.ShortId));
        Assert.DoesNotContain(analysis.Observations, o => o.RuleId.StartsWith("conn.loss", StringComparison.Ordinal));
        Assert.Contains("not assessed over TCP", Assert.Single(analysis.Rules, r => r.RuleId == "conn.loss.sustained").Reason);
    }

    [Fact]
    public void LiveDiagnosticsDoNotCallTcpPacketLossHealthy()
    {
        var clock = new FixedClock();
        var engine = new DiagnosticIntelligenceEngine(DiagnosticRuleSet.Default(), clock);
        DiagnosticReport report = null!;
        for (var i = 0; i < 60; i++)
        {
            clock.Advance();
            report = engine.Evaluate(Sample(i, tcp: true, loss: 0, jitter: 4));
        }

        Assert.Null(report.Findings!.FirstOrDefault(f => f.RuleId == DiagnosticRuleIds.PacketLoss && f.IsActive));
        var connection = report.Assessments!.Single(a => a.Domain == DiagnosticDomain.Connection);
        Assert.Contains("not assessed over TCP", connection.CoverageNote);
        Assert.DoesNotContain("packet loss (uplink) mean 0", connection.Evidence);
        var loss = report.Inputs!.Single(i => i.Key == DiagnosticMetrics.PacketLoss);
        Assert.NotEqual(InputState.Evaluated, loss.State);
        Assert.Contains("not assessed over TCP", loss.Reason);
    }

    private sealed class FixedClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => HistoryFixture.T0.AddTicks(ticks);
        public void Advance() => ticks += TimeSpan.TicksPerSecond;
    }
}
