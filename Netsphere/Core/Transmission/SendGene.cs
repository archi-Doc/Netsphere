// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;

#pragma warning disable SA1401 // Fields should be private

namespace Netsphere.Core;

[ValueLinkObject(Restricted = true)]
internal partial class SendGene
{// using (transmission.lockObject.EnterScope())
    internal enum State
    {
        Initial, // Waiting to be sent.
        Sent, // Sent once.
        Resent, // Sent more than once.
        LossDetected, // Requires resending due to presumed packet loss.
    }

    [Link(Primary = true, Type = ChainType.SlidingList, Name = "GeneSerialList")]
    public SendGene(SendTransmission sendTransmission)
    {
        this.SendTransmission = sendTransmission;
        this.CongestionControl = sendTransmission.Connection.GetCongestionControl(); // Keep a CongestionContro instance as a member variable, since it may be subject to change.
    }

    #region FieldAndProperty

    public SendTransmission SendTransmission { get; }

    public ICongestionControl CongestionControl { get; }

    public BytePool.RentedMemory Packet { get; private set; }

    public long SentMics { get; private set; }

    public State CurrentState { get; private set; }

    public int SendCount { get; private set; } // How many datagrams have been sent for this gene.

    public int GeneSerial
        => this.GeneSerialListLink.Position;

    internal object? Node; // using (this.CongestionControl.lockObject.EnterScope())

    internal int Taichi; // using (this.CongestionControl.lockObject.EnterScope()), NoCongestionControl: the multiplier of the retransmission timeout.

    internal long LossMics; // using (this.CongestionControl.lockObject.EnterScope()), CubicCongestionControl: when the loss of the gene was detected (0: it was not sent again because of a detected loss).

    public bool CanSend
        => this.SendTransmission.Mode != NetTransmissionMode.Disposed &&
        this.SendTransmission.Connection.CurrentState == Connection.State.Open;

    public bool CanResend
        => (Mics.FastSystem - this.SentMics) > this.SendTransmission.Connection.MinimumRtt;

    /*public bool CanResend
    {
        get
        {
            if (this.CurrentState == State.Sent ||
            this.CurrentState == State.Resent ||
            this.CurrentState == State.LossDetected)
            {// Sent
                var threshold = this.SendTransmission.Connection.MinimumRtt;
                if (Mics.FastSystem - this.SentMics < threshold)
                {// Suppress the resending.
                    return false;
                }
            }

            // Initial or LossDetected
            return true;
        }
    }*/

    #endregion

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSend(BytePool.RentedMemory toBeMoved)
    {
        this.Packet = toBeMoved;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetLossDetected()
    {
        this.CurrentState = State.LossDetected;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Resend_NotThreadSafe(NetSender netSender, int additional)
    {
        if (!this.CanResend)
        {// Suppress resending.
            return true;
        }

        this.CurrentState = State.Resent;
        return this.Send_NotThreadSafe(netSender, additional);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Send_NotThreadSafe(NetSender netSender, int additional)
    {
        using (this.CongestionControl.SyncObject.EnterScope())
        {
            return this.SendCore(netSender, additional);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int? Dispose(bool ack, bool delivered = false)
    {// using (SendTransmissions.lockObject.EnterScope())
        // ack: an acknowledgement has arrived. delivered: it has not, but the response shows that the gene has arrived.
        int? rtt;
        using (this.CongestionControl.SyncObject.EnterScope())
        {
            // Retransmissions update both fields under the congestion lock. Capture the RTT and remove
            // the gene in the same critical section so a retransmission cannot make this sample ambiguous.
            rtt = ack && this.SendCount == 1 && this.Packet.IsRented
                ? (int)Math.Clamp(Mics.FastSystem - this.SentMics, 0, int.MaxValue)
                : null;
            if (delivered)
            {
                this.CongestionControl.ReportDelivered(this);
            }

            this.CongestionControl.RemoveInFlight(this, ack);
            this.Packet = this.Packet.Return();
        }

        this.Goshujin = null;
        return rtt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DisposeMemory(bool delivered = false)
    {// using (SendTransmissions.lockObject.EnterScope())
        using (this.CongestionControl.SyncObject.EnterScope())
        {
            if (delivered)
            {
                this.CongestionControl.ReportDelivered(this);
            }

            this.CongestionControl.RemoveInFlight(this, false);
            this.Packet = this.Packet.Return();
        }
    }

    public override string ToString()
        => $"Send gene {this.GeneSerial}";

    private bool SendCore(NetSender netSender, int additional)
    {
        var packet = this.Packet;
        if (!this.CanSend || !packet.IsRented || !packet.TryIncrement())
        {// MemoryOwner has been returned to the pool (Disposed).
            return false;
        }

        var connection = this.SendTransmission.Connection;
        var currentMics = Mics.FastSystem;

        if (NetConstants.LogLowLevelNet)
        {
            connection.Logger.GetWriter(LogLevel.Debug)?.Write($"{connection.ConnectionIdText} {connection.ConnectionTerminal.NetTerminal.NetTerminalString} to {connection.DestinationEndpoint.ToString()}, Send gene {this.GeneSerialListLink.Position} {this.CurrentState.ToString()} {packet.Memory.Length}");
        }

        if (connection.MinimumNumberOfRelays == 0)
        {// No relay
            netSender.Send_NotThreadSafe(connection.DestinationEndpoint.EndPoint, packet);
        }
        else
        {// Relay
            if (!connection.CorrespondingRelayKey.TryEncrypt(connection.MinimumNumberOfRelays, new NetAddress(connection.DestinationEndpoint), packet.Span, out var encrypted, out var relayEndpoint))
            {
                packet.Return();
                return false;
            }

            packet.Return();
            netSender.Send_NotThreadSafe(relayEndpoint.EndPoint, encrypted);
        }

        this.SentMics = currentMics;
        this.SendCount++;
        connection.MarkUnanswered(currentMics);
        if (this.CurrentState == State.Initial)
        {// First send
            this.CurrentState = State.Sent;
            connection.IncrementSendCount();
        }
        else
        {// Resend (Sent, Resent, LossDetected)
            this.CurrentState = State.Resent;
            connection.IncrementResendCount();
        }

        this.CongestionControl.AddInFlight(this, additional);
        return true;
    }
}
