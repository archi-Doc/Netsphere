// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Numerics;
using System.Runtime.CompilerServices;

namespace Netsphere.Core;

/// <summary>
/// Controls the send window and retransmissions using CUBIC-based congestion control.
/// </summary>
public class CubicCongestionControl : ICongestionControl
{
    private const double BrakeThreshold = 0.05d;
    private const int CubicThreshold = 10;
    private const double InitialCwnd = 10;
    private const double MaxCwnd = 10_000;
    private const double MinCwnd = 2;
    private const double MinLossyCwnd = InitialCwnd; // The lower limit when packets are lost although the path is not congested (see GetMinCwnd).
    private const double InterruptionThreshold = 0.5d; // The ratio of lost packets above which the path is not only lossy.
    private const double BurstRatio = 1.5d;
    private const double BurstRatioInv = 1.0d / BurstRatio;
    private const double Beta = 0.2d;
    private const double WtcpRatio = 3d * Beta / (2d - Beta);
    private const double FastConvergenceRatio = (2d - Beta) / 2d;
    private const ulong CubicFactor = (1ul << 40) / 410ul;
    private const int HystartMinCwnd = 16;
    private const int HystartRttSamples = 8;
    private const int HystartMinEta = 4_000;
    private const int HystartMaxEta = 16_000;
    private const int MaxFreeNodes = 1_024;

    /// <summary>
    /// Calculates an approximate cubic root.
    /// </summary>
    /// <param name="a">The value.</param>
    /// <returns>The cubic root.</returns>
    public static uint CubicRoot(ulong a)
    {
        var b = 64 - BitOperations.LeadingZeroCount(a);
        if (b < 7)
        {
            return ((uint)v[(int)a] + 35) >> 6;
        }

        b = ((b * 84) >> 8) - 1;
        var shift = (int)(a >> (b * 3));
        var x = (((uint)v[shift] + 10) << b) >> 6;
        x = (2 * x) + (uint)(a / ((ulong)x * (ulong)(x - 1)));
        x = (x * 341) >> 10;
        return x;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CubicCongestionControl"/> class. The library creates it.
    /// </summary>
    /// <param name="connection">The connection.</param>
    public CubicCongestionControl(Connection connection)
    {
        this.Connection = connection;
        this.cwnd = InitialCwnd;
        this.ssthresh = MaxCwnd;
        this.slowstart = true;
        this.capacity = 1; // An unused window lets one gene through at once.
        this.capacityInt = 1;
        this.UpdateRegen();

        if (NetConstants.LogLowLevelNet &&
            connection.IsClient)
        {
            this.logger = this.Connection.ConnectionTerminal.NetBase.LogUnit.RootLogService.GetLogger<CubicCongestionControl>();
        }
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets or sets the connection.
    /// </summary>
    public Connection Connection { get; set; }

    /// <summary>
    /// Gets the number of packets that were sent but not acknowledged yet.
    /// </summary>
    public int NumberInFlight
        => this.genesInFlight.Count;

    /// <summary>
    /// Gets a value indicating whether the send window is full.
    /// </summary>
    public bool IsCongested
        => this.genesInFlight.Count >= this.capacityInt;

    /// <summary>
    /// Gets the approximate ratio of packets that had to be sent again.
    /// </summary>
    public double FailureRatio
    {
        get
        {
            var total = this.positiveFactor + this.negativeFactor;
            if (total == 0)
            {
                return 0;
            }
            else
            {
                return (this.negativeFactor - 1d) / total; // Decrease sensitivity by subtracting 1.
            }
        }
    }

    Lock ICongestionControl.SyncObject => this.lockObject;

    private static ReadOnlySpan<byte> v =>
    [
        0, 54, 54, 54,  118, 118, 118, 118,
        123,  129,  134,  138,  143,  147,  151,  156,
        157,  161,  164,  168,  170,  173,  176,  179,
        181,  185,  187,  190,  192,  194,  197,  199,
        200,  202,  204,  206,  209,  211,  213,  215,
        217,  219,  221,  222,  224,  225,  227,  229,
        231,  232,  234,  236,  237,  239,  240,  242,
        244,  245,  246,  248,  250,  251,  252,  254,
    ];

    private readonly ILogger? logger;

    private readonly Lock lockObject = new();
    private readonly UnorderedLinkedList<SendGene> genesInFlight = new(); // Retransmission mics, gene
    private readonly Queue<SendGene> genesLossDetected = new();
    private readonly Stack<UnorderedLinkedList<SendGene>.Node> freeNodes = new(); // Detached nodes of genesInFlight, used again to avoid an allocation per gene.

    // Smoothing transmissions
    private double capacity; // Equivalent to cwnd, but increases gradually to prevent mass transmission at once.
    private int capacityInt; // (int)this.capacity
    private double regen; // Number of packets that can be transmitted per ms.
    private double boost; // Number of packets that can be boost-transmitted per ms.
    private long boostMicsMax; // Upper limit of boost time.
    private long boostMics; // Remaining boost time.

    // Cubic
    private bool capacityLimited;
    private int cubicCount;
    private long cubicIntervalMics; // Time covered by cubicCount.
    private int ackCount;
    private double increasePerAck; // 1 / this.cnt
    private double cwnd; // Upper limit of the total number of genes in-flight.
    private double tcpCwnd;
    private double ssthresh;
    private ulong k;
    private double originPoint;
    private bool slowstart;

    // Packet loss
    private long epochStart;
    private double lastMaxCwnd;
    private long refractoryMics;
    private long brakeMics; // When the brake was last applied.
    private long resendMics; // When the last round of timeout retransmissions started.
    private bool acknowledged = true; // Whether a gene has been acknowledged since the window was last reduced.
    private uint deliverySuccess;
    private uint deliveryFailure;
    private double positiveFactor;
    private double negativeFactor;
    private double power;

    // Hystart
    private long currentRoundMics;
    private int previousMinRtt;
    private int currentMinRtt = int.MaxValue;
    private int currentRttSamples;

    #endregion

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void ICongestionControl.AddInFlight(SendGene sendGene, int additional)
    {
        using (this.lockObject.EnterScope())
        {
            if (sendGene.Node is UnorderedLinkedList<SendGene>.Node node)
            {
                this.genesInFlight.MoveToLast(node);
            }
            else if (this.freeNodes.TryPop(out var free))
            {
                free.UnsafeChangeValue(sendGene);
                this.genesInFlight.AddLast(free);
                sendGene.Node = free;
            }
            else
            {
                sendGene.Node = this.genesInFlight.AddLast(sendGene);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void ICongestionControl.RemoveInFlight(SendGene sendGene, bool ack)
    {
        using (this.lockObject.EnterScope())
        {
            if (ack && sendGene.Node is not null)
            {
                this.ackCount++;
                this.acknowledged = true;
                this.ReportDeliverySuccess();
                if (sendGene.CurrentState == SendGene.State.Sent)
                {
                    this.Connection.ResetTaichi();
                }
            }

            if (sendGene.Node is UnorderedLinkedList<SendGene>.Node node)
            {
                // Console.WriteLine($"RemoveInFlight {this.Connection.IsClient} {sendGene.GeneSerial}/{sendGene.SendTransmission.GeneSerialMax}");
                this.ReleaseNode(sendGene, node);
            }
        }
    }

    void ICongestionControl.LossDetected(SendGene sendGene)
    {
        using (this.lockObject.EnterScope())
        {
            if (sendGene.Node is null || sendGene.CurrentState == SendGene.State.LossDetected)
            {
                return;
            }

            sendGene.SetLossDetected();
            this.genesLossDetected.Enqueue(sendGene);
        }
    }

    bool ICongestionControl.Process(NetSender netSender, long elapsedMics, double elapsedMilliseconds)
    {// lock (ConnectionTerminal.CongestionControlList)
        if (this.Connection.IsDisposed)
        {// The connection is disposed.
            return false;
        }

        using (this.lockObject.EnterScope())
        {// To prevent deadlocks, the lock order for CongestionControl must be the lowest, and it must not acquire locks by calling functions of other classes.
            /*var nif = (double)this.NumberInFlight;
            if (nif > 0d)
            {
                nif = this.genesLossDetected.Count / nif;
                if (nif > 0d)
                {
                    Console.WriteLine($"{this.genesLossDetected.Count} {nif:F2}");
                }
            }*/

            // CongestionControl: Positive/Negative factor
            this.ProcessFactor();

            // CongestionControl: Cubic (cwnd)
            this.capacityLimited |= (this.genesInFlight.Count * 8) >= (this.capacityInt * 7);
            this.cubicIntervalMics += elapsedMics;
            if (this.cubicCount++ >= CubicThreshold)
            {
                if (this.capacityLimited)
                {// Capacity limited
                    this.capacityLimited = false;
                    this.UpdateCubic((double)this.ackCount);
                    this.UpdateRegen();

                    if (NetConstants.LogLowLevelNet)
                    {
                        this.logger?.GetWriter(LogLevel.Debug)?.Write($"cwnd:{this.cwnd:F2} {this.increasePerAck:F3} k:{this.k:F2} tcp:{this.tcpCwnd:F2}");
                        // Console.WriteLine($"cwnd:{this.cwnd:F2} {this.increasePerAck:F3} k:{this.k:F2} tcp:{this.tcpCwnd:F2}");
                    }
                }
                else if (this.epochStart != 0)
                {// The window was not in use, so this interval does not belong to the cubic epoch. Otherwise the window would jump far above the last maximum after a pause.
                    this.epochStart = Math.Min(this.epochStart + this.cubicIntervalMics, Mics.FastSystem);
                }

                this.cubicCount = 0;
                this.cubicIntervalMics = 0;
                this.ackCount = 0;
            }

            // CongestionControl: Capacity
            this.CalculateCapacity(elapsedMics, elapsedMilliseconds);
            this.capacityInt = (int)this.capacity;

            // this.logger?.GetWriter(LogLevel.Debug)?.Write($"{(capacityLimited ? "CAP " : string.Empty)}current/cap/cwnd {this.NumberOfGenesInFlight}/{this.capacity:F1}/{this.cwnd:F1} regen {this.regen:F2} boost {this.boost:F2} mics/max {this.boostMics}/{this.boostMicsMax}");

            // Resend
            this.ProcessResend(netSender);
        }

        return true;
    }

    void ICongestionControl.AddRtt(int rttMics)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.slowstart)
            {
                // The sample count and minimum belong to the same round. Updating them under the
                // reset lock prevents a concurrent sample from being split between two rounds.
                this.currentRttSamples++;
                this.currentMinRtt = Math.Min(this.currentMinRtt, rttMics);
            }
        }
    }

    private void ProcessFactor()
    {
        if (Mics.FastSystem <= this.refractoryMics)
        {
            return;
        }

        if (this.cubicCount == 0 || this.power == 0)
        {
            this.power = Math.Pow(0.5, 1000d / this.Connection.MinimumRtt);
        }

        this.positiveFactor += Volatile.Read(ref this.deliverySuccess);
        this.negativeFactor += Volatile.Read(ref this.deliveryFailure);
        Volatile.Write(ref this.deliverySuccess, 0);
        Volatile.Write(ref this.deliveryFailure, 0);

        var failureRatio = this.FailureRatio;
        if (failureRatio > BrakeThreshold)
        {
            if (NetConstants.LogLowLevelNet)
            {
                this.logger?.GetWriter(LogLevel.Debug)?.Write($"Brake: {this.Connection.Taichi},{failureRatio:F3}");
                this.logger?.GetWriter(LogLevel.Debug)?.Write($"+{this.positiveFactor:F3} -{this.negativeFactor:F3} : {failureRatio:F3} power {this.power:F3}");
            }

            var lossRatio = this.negativeFactor / (this.positiveFactor + this.negativeFactor);
            this.positiveFactor = 0;
            this.negativeFactor = 0;
            this.Brake(lossRatio);
        }
        else
        {
            // Console.WriteLine($"+{this.positiveFactor:F3} -{this.negativeFactor:F3} : {failureFactor:F3} power {this.power:F3}");

            this.positiveFactor *= this.power;
            this.negativeFactor *= this.power;
        }
    }

    private void Brake(double lossRatio)
    {
        this.brakeMics = Mics.FastSystem;
        this.refractoryMics = this.brakeMics + this.Connection.SmoothedRtt;
        if (!this.acknowledged)
        {// Nothing has been acknowledged since the last reduction. This is the same interruption, and the retransmission interval already limits the traffic.
            return;
        }

        this.acknowledged = false;
        this.epochStart = 0;
        if (this.cwnd < this.lastMaxCwnd)
        {// Fast convergence
            this.lastMaxCwnd = this.cwnd * FastConvergenceRatio;
        }
        else
        {
            this.lastMaxCwnd = this.cwnd;
        }

        var minCwnd = Math.Min(this.cwnd, this.GetMinCwnd(lossRatio)); // A loss never raises the window.
        this.cwnd *= 1 - Beta;
        if (this.cwnd < minCwnd)
        {
            this.cwnd = minCwnd;
        }

        this.ssthresh = this.cwnd;
    }

    private double GetMinCwnd(double lossRatio)
    {
        if (lossRatio >= InterruptionThreshold)
        {// Most packets are lost: the path is interrupted, or its rate is limited far below the current one.
            return MinCwnd;
        }

        // The packets are lost without a queue, for example by a poor radio link. A smaller window would not reduce the loss.
        // It would only make every loss wait for the timeout, because the loss detection needs further packets that arrive after the lost one.
        return this.IsQueueing() ? MinCwnd : MinLossyCwnd;
    }

    private bool IsQueueing()
    {// A congested link delays the packets in its queue before it drops them. The round-trip time includes the ack delay of the peer.
        var queueingMics = this.Connection.SmoothedRtt - this.Connection.MinimumRtt;
        return queueingMics > (this.Connection.MinimumRtt >> 2) + NetConstants.AckDelayMics;
    }

    private void ProcessResend(NetSender netSender)
    {// using (this.lockObject.EnterScope())
        int resendCapacity = 1 + (int)this.boost; // betacode
        SendGene? gene;

        // Loss detection
        var lossCount = this.genesLossDetected.Count;
        while (resendCapacity > 0 && netSender.CanSend && lossCount-- > 0 && this.genesLossDetected.TryDequeue(out gene))
        {
            if (gene.Node is not UnorderedLinkedList<SendGene>.Node node || gene.CurrentState != SendGene.State.LossDetected)
            {
                continue;
            }

            if (!gene.CanResend)
            {
                this.genesLossDetected.Enqueue(gene);
                continue;
            }

            resendCapacity--;
            this.ReportDeliveryFailure();
            if (!gene.Resend_NotThreadSafe(netSender, 0))
            {// Cannot send
                this.ReleaseNode(gene, node);
            }
            else
            {// Resend
                if (NetConstants.LogLowLevelNet)
                {
                    this.logger?.GetWriter(LogLevel.Debug)?.Write($"Resend(loss detection): {gene.GeneSerial}");
                }

                this.genesInFlight.MoveToLast(node);  // Move to the last.
            }
        }

        var currentMics = Mics.FastSystem;
        var timeout = this.Connection.RetransmissionTimeout;
        var taichiTimeout = this.Connection.TaichiTimeout;
        while (resendCapacity > 0 && netSender.CanSend && this.genesInFlight.First is { } firstNode)
        {// Retransmission. (Do not check IsCongested, as it causes Genes in-flight to be stuck and stops transmission)
            gene = firstNode.Value;
            if (!gene.CanResend)
            {
                break;
            }

            // A round continues until every gene sent before it has been resent, even though the interval to the next round has already been extended.
            // Otherwise each round would resend only a few genes, and the first gene, without which the peer ignores the others, might not get its turn.
            var elapsedMics = currentMics - gene.SentMics;
            if (gene.SentMics >= this.resendMics || elapsedMics < timeout)
            {
                if (elapsedMics < taichiTimeout)
                {
                    break;
                }

                this.resendMics = currentMics;
                this.Connection.DoubleTaichi();
            }

            resendCapacity--;
            if (this.brakeMics < this.resendMics)
            {// A round is a single loss event.
                this.ReportDeliveryFailure();
            }

            if (NetConstants.LogLowLevelNet)
            {
                this.logger?.GetWriter(LogLevel.Debug)?.Write($"Resend(timeout2): {gene.GeneSerial}/{gene.SendTransmission.GeneSerialMax} ({this.Connection.IsClient}) {gene.SendTransmission.Connection.RetransmissionTimeout} mics");
            }

            if (!gene.Resend_NotThreadSafe(netSender, 0))
            {// Cannot send
                this.ReleaseNode(gene, firstNode);
            }
            else
            {// Move to the last.
                this.genesInFlight.MoveToLast(firstNode);
            }
        }
    }

    private void CalculateCapacity(long elapsedMics, double elapsedMilliseconds)
    {
        if (this.capacityInt <= this.genesInFlight.Count)
        {// Capacity limited
            if (this.boostMics > 0)
            {// Boost
                this.capacity += this.boost * elapsedMilliseconds;

                if (this.capacity >= this.cwnd)
                {
                    this.capacity = this.cwnd;

                    this.boostMics += elapsedMics;
                    if (this.boostMics > this.boostMicsMax)
                    {
                        this.boostMics = this.boostMicsMax;
                    }
                }
                else
                {
                    this.boostMics -= elapsedMics;
                }
            }
            else
            {// Normal
                this.capacity += this.regen * elapsedMilliseconds;

                if (this.capacity >= this.cwnd)
                {
                    this.capacity = this.cwnd;

                    this.boostMics += elapsedMics;
                    if (this.boostMics > this.boostMicsMax)
                    {
                        this.boostMics = this.boostMicsMax;
                    }
                }
            }
        }
        else
        {// Not capacity limited (capacity > this.genesInFlight.Count).
            var upperLimit = this.genesInFlight.Count + Math.Max(this.boost, 1d); // At least one gene: otherwise a boost below one gene per round makes an unused window congested.
            if (this.capacity > upperLimit)
            {
                this.capacity = upperLimit;
            }

            this.boostMics += elapsedMics;
            if (this.boostMics > this.boostMicsMax)
            {
                this.boostMics = this.boostMicsMax;
            }
        }
    }

    private void UpdateCubic(double acked)
    {
        if (this.slowstart)
        {// Hystart
            var currentMinRtt = this.currentMinRtt;
            var currentRttSamples = this.currentRttSamples;

            if (this.cwnd >= HystartMinCwnd &&
                currentRttSamples >= HystartRttSamples &&
                currentMinRtt != 0 &&
                this.previousMinRtt != 0)
            {
                var eta = Math.Clamp(currentMinRtt >> 3, HystartMinEta, HystartMaxEta);
                if (currentMinRtt >= (this.previousMinRtt + eta))
                {// Exit slow start
                    if (NetConstants.LogLowLevelNet)
                    {
                        this.logger?.GetWriter(LogLevel.Debug)?.Write($"Hystart MinRtt Current  {currentMinRtt / 1000} ms Previous {this.previousMinRtt / 1000} ms");
                        this.logger?.GetWriter(LogLevel.Debug)?.Write("Exit slow start");
                    }

                    this.slowstart = false;
                }
            }

            if ((Mics.FastSystem - this.currentRoundMics) > this.Connection.SmoothedRtt)
            {
                this.currentRoundMics = Mics.FastSystem;
                if (currentRttSamples >= HystartRttSamples)
                {
                    this.previousMinRtt = currentMinRtt;
                }

                this.currentRttSamples = 0;
                this.currentMinRtt = int.MaxValue;
            }
        }

        if (this.slowstart)
        {
            // var cwnd = Math.Min(this.cwnd + acked, this.ssthresh);
            var cwnd = this.cwnd + acked;
            if (cwnd > this.ssthresh)
            {
                this.slowstart = false;
            }
            else
            {
                this.cwnd = Math.Min(cwnd, MaxCwnd);
                return;
            }
        }

        if (this.cwnd < MinLossyCwnd && !this.IsQueueing())
        {// After an interruption, or a series of losses that looked like one: return to the initial window as quickly as a new connection reaches it.
            this.cwnd = Math.Min(this.cwnd + acked, MinLossyCwnd);
            this.epochStart = 0;
            return;
        }

        if (this.epochStart == 0)
        {
            this.epochStart = Mics.FastSystem;
            if (this.cwnd < this.lastMaxCwnd)
            {
                this.k = CubicRoot(CubicFactor * (ulong)(this.lastMaxCwnd - this.cwnd));
                this.originPoint = this.lastMaxCwnd;
            }
            else
            {
                this.k = 0;
                this.originPoint = this.cwnd;
            }

            this.tcpCwnd = this.cwnd;
        }

        var t = (ulong)(Mics.FastSystem + this.Connection.MinimumRtt - this.epochStart); // Mics
        t >>= 10; // Milliseconds

        ulong offset;
        double target;
        if (t > this.k)
        {
            offset = t - this.k;
            target = this.originPoint + ((410ul * offset * offset * offset) >> 40);
        }
        else
        {
            offset = this.k - t;
            target = this.originPoint - ((410ul * offset * offset * offset) >> 40);
        }

        if (target > this.cwnd)
        {
            this.increasePerAck = (target - this.cwnd) / this.cwnd;
        }
        else
        {
            this.increasePerAck = 0.01d / this.cwnd;
        }

        if (this.lastMaxCwnd == 0 && this.increasePerAck < 0.05d)
        {
            this.increasePerAck = 0.05d;
        }

        // Tcp friendliness
        this.tcpCwnd += WtcpRatio * acked / this.cwnd;
        if (this.tcpCwnd > this.cwnd)
        {
            var ratio = (this.tcpCwnd - this.cwnd) / this.cwnd;
            if (this.increasePerAck < ratio)
            {
                this.increasePerAck = ratio;
            }
        }

        this.increasePerAck = Math.Min(this.increasePerAck, 0.5);
        // Console.WriteLine($"cwnd {this.cwnd:F2} = cwnd + acked {acked:F2} * increasePerAck {this.increasePerAck:F3}");//
        this.cwnd += acked * this.increasePerAck; // MaxCwnd
        if (this.cwnd > MaxCwnd)
        {
            this.cwnd = MaxCwnd;
        }

        // Console.WriteLine($"cwnd2 {this.cwnd:F2}");
    }

    private void UpdateRegen()
    {
        var r = this.cwnd / this.Connection.SmoothedRtt * 1000;
        this.regen = r;
        this.boost = r * BurstRatio;
        this.boostMicsMax = (long)(this.Connection.SmoothedRtt * BurstRatioInv); // RTT / BurstRatio
    }

    private void ReleaseNode(SendGene gene, UnorderedLinkedList<SendGene>.Node node)
    {// using (this.lockObject.EnterScope())
        this.genesInFlight.Remove(node);
        gene.Node = default;
        node.UnsafeChangeValue(null!); // A detached node keeps its value, and it must not keep the gene and its transmission alive.
        if (this.freeNodes.Count < MaxFreeNodes)
        {
            this.freeNodes.Push(node);
        }
    }

    private void ReportDeliverySuccess()
    {
        if (Mics.FastSystem > this.refractoryMics)
        {
            Interlocked.Increment(ref this.deliverySuccess);
        }
    }

    private void ReportDeliveryFailure()
    {
        if (Mics.FastSystem > this.refractoryMics)
        {
            Interlocked.Increment(ref this.deliveryFailure);
        }
    }
}
