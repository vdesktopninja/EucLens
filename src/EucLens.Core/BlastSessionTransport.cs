namespace EucLens.Core;

/// <summary>
/// Units and the TCP packet-loss caveat from Omnissa KB 89350, "Horizon Remote Protocol Performance Counters"
/// (https://kb.omnissa.com/s/article/89350). The article text used here is the English body returned by
/// <c>https://kb.omnissa.com/services/apexrest/v1/article?docid=89350&amp;lang=en_us</c>.
/// </summary>
public static class BlastSessionTransport
{
    /// <summary>KB 89350: "Jitter (Uplink) - Network jitter for uplink in Milliseconds."</summary>
    public const string JitterUnit = "ms";
    /// <summary>KB 89350: "Estimated Bandwidth (Uplink) - Estimated network bandwidth for uplink in Kbps."</summary>
    public const string EstimatedBandwidthUnit = "Kbps";
    /// <summary>KB 89350: instantaneous byte counters are "bytes (per second)".</summary>
    public const string InstantaneousBytesUnit = "bytes/s";
    public const string PacketLossUnit = "%";

    /// <summary>The label EUC Lens stored before KB 89350 was applied. The counter value was not scaled.</summary>
    public const string LegacyUnverifiedUnit = "raw (unit unverified)";
    /// <summary>The label stored for instantaneous byte counters before the per-second unit was adopted. The value was not scaled.</summary>
    public const string LegacyIntervalUnit = "raw (interval unverified)";

    /// <summary>
    /// Shown instead of a packet-loss percentage when the byte counters show traffic on TCP only.
    /// KB 89350 Note 1: "Blast does not have insight into what is occurring in the TCP stack. If your session uses TCP,
    /// this metric will not increment from zero. The exception will be if the network connection is lost completely,
    /// there will be some loss until the session times out."
    /// </summary>
    public const string PacketLossNotAssessedReason =
        "not assessed over TCP: Blast does not measure uplink packet loss on TCP (KB 89350). The counter stays at zero unless the connection is lost completely, and that reading is not reported as a loss percentage.";

    public const string TransportUnknown = "N/A (negotiated transport not exposed)";
    public const string TransportTcp =
        "TCP inferred from Blast byte counters (UDP stayed at zero while TCP advanced); negotiated transport is not a separate counter";
    public const string TransportUdp =
        "UDP or mixed inferred from Blast byte counters (UDP advanced); negotiated transport is not a separate counter";

    public enum Evidence { Unknown, TcpOnly, UdpOrMixed }

    /// <summary>
    /// TCP only when all four cumulative byte counters were read, UDP received and transmitted are both zero, and TCP has carried bytes.
    /// Any UDP byte means the loss counter can be assessed. Both sides at zero, or any counter missing, is unknown: a zero is then left as a measurement.
    /// This is where traffic flowed, not the negotiated transport Horizon does not publish.
    /// </summary>
    public static Evidence Classify(IReadOnlyDictionary<string, Metric>? blast)
    {
        if (!TryBytes(blast, "udpReceivedBytes", out var udpReceived)) return Evidence.Unknown;
        if (!TryBytes(blast, "udpTransmittedBytes", out var udpTransmitted)) return Evidence.Unknown;
        if (!TryBytes(blast, "tcpReceivedBytes", out var tcpReceived)) return Evidence.Unknown;
        if (!TryBytes(blast, "tcpTransmittedBytes", out var tcpTransmitted)) return Evidence.Unknown;
        if (udpReceived + udpTransmitted > 0) return Evidence.UdpOrMixed;
        if (tcpReceived + tcpTransmitted > 0) return Evidence.TcpOnly;
        return Evidence.Unknown;
    }

    public static string TransportLabel(IReadOnlyDictionary<string, Metric>? blast) => Classify(blast) switch
    {
        Evidence.TcpOnly => TransportTcp,
        Evidence.UdpOrMixed => TransportUdp,
        _ => TransportUnknown,
    };

    /// <summary>
    /// An available packet-loss reading on TCP-only traffic is not a measurement. The value is cleared (never left as zero);
    /// the raw counter is kept so a PerfMon comparison can still see what the agent published.
    /// </summary>
    public static Metric PresentPacketLoss(Metric measured, IReadOnlyDictionary<string, Metric>? blast)
    {
        if (measured.Status != MetricStatus.Available || Classify(blast) != Evidence.TcpOnly) return measured;
        var unit = string.IsNullOrEmpty(measured.Unit) ? PacketLossUnit : measured.Unit;
        return new(null, unit, PacketLossNotAssessedReason, measured.Source, measured.Timestamp, measured.RawValue,
            MetricStatus.Unavailable, null, measured.Scope);
    }

    public static Metric PresentPacketLoss(SessionSnapshot snapshot) =>
        PresentPacketLoss(snapshot.Connection.PacketLoss, snapshot.BlastMetrics);

    /// <summary>
    /// The unit KB 89350 documents for this counter key. Recordings made before that unit was adopted stored the unscaled
    /// value under <see cref="LegacyUnverifiedUnit"/> or <see cref="LegacyIntervalUnit"/>; those labels are read as the documented unit.
    /// Any other unit is left unchanged. The recording file is not rewritten.
    /// </summary>
    public static Metric WithDocumentedUnit(string key, Metric metric)
    {
        var unit = DocumentedUnit(key, metric.Unit);
        return unit is null || unit == metric.Unit ? metric : metric with { Unit = unit };
    }

    public static string? DocumentedUnit(string key, string unit)
    {
        var legacy = unit.Equals(LegacyUnverifiedUnit, StringComparison.OrdinalIgnoreCase)
            || unit.Equals(LegacyIntervalUnit, StringComparison.OrdinalIgnoreCase);
        return key switch
        {
            "jitter" when legacy || unit.Equals(JitterUnit, StringComparison.OrdinalIgnoreCase) => JitterUnit,
            "estimatedBandwidth" when legacy || unit.Equals(EstimatedBandwidthUnit, StringComparison.OrdinalIgnoreCase) => EstimatedBandwidthUnit,
            "udpReceivedInstantaneous" or "udpTransmittedInstantaneous" or "tcpReceivedInstantaneous" or "tcpTransmittedInstantaneous"
                when legacy || unit.Equals(InstantaneousBytesUnit, StringComparison.OrdinalIgnoreCase) => InstantaneousBytesUnit,
            _ => null,
        };
    }

    private static bool TryBytes(IReadOnlyDictionary<string, Metric>? blast, string key, out double value)
    {
        value = 0;
        if (blast is null || !blast.TryGetValue(key, out var metric)) return false;
        if (metric.Status != MetricStatus.Available || metric.Value is not { } v || !double.IsFinite(v) || v < 0) return false;
        value = v;
        return true;
    }
}
