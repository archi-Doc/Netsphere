// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;

namespace Netsphere.Core;

internal class NoCongestionControl : ICongestionControl
{
    private const int MaxFreeNodes = 1_024;

    #region FieldAndProperty

    public Lock SyncObject => this.lockObject;

    public int NumberInFlight
        => this.genesInFlight.Count;

    public bool IsCongested
        => false;

    private readonly Lock lockObject = new();
    private readonly OrderedMultiMap<long, SendGene> genesInFlight = new(); // Retransmission mics, gene
    private readonly Stack<OrderedMultiMap<long, SendGene>.Node> freeNodes = new(); // Removed nodes of genesInFlight, used again to avoid an allocation per gene.

    #endregion

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void ICongestionControl.AddInFlight(SendGene sendGene, int additional)
    {
        using (this.lockObject.EnterScope())
        {
            var connection = sendGene.SendTransmission.Connection;
            sendGene.Taichi = sendGene.CurrentState == SendGene.State.Sent ? connection.Taichi : connection.GetNextTaichi(sendGene.Taichi);
            var rto = Mics.FastSystem + connection.GetTaichiTimeout(sendGene.Taichi) + additional;
            if (NetConstants.LogLowLevelNet)
            {
                // sendGene.SendTransmission.Connection.Logger.GetWriter(LogLevel.Debug)?.Write($"RTT {sendGene.SendTransmission.Connection.SmoothedRtt}, var {sendGene.SendTransmission.Connection.RttVar}, Taichi timeout {sendGene.SendTransmission.Connection.TaichiTimeout}, RTO {sendGene.SendTransmission.Connection.RetransmissionTimeout}");
            }

            if (sendGene.Node is OrderedMultiMap<long, SendGene>.Node node)
            {
                this.genesInFlight.SetNodeKey(node, rto);
            }
            else if (this.freeNodes.TryPop(out var free))
            {
                (sendGene.Node, _) = this.genesInFlight.Add(rto, sendGene, free);
            }
            else
            {
                (sendGene.Node, _) = this.genesInFlight.Add(rto, sendGene);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void ICongestionControl.RemoveInFlight(SendGene sendGene, bool ack)
    {
        using (this.lockObject.EnterScope())
        {
            if (ack)
            {// Only an acknowledgement shows that the path works; disposing an unacknowledged gene must not reset the resend backoff.
                sendGene.SendTransmission.Connection.ProcessAcknowledged(sendGene.SendCount, sendGene.SentMics, true);
            }

            if (sendGene.Node is OrderedMultiMap<long, SendGene>.Node node)
            {
                this.ReleaseNode(sendGene, node);
            }
        }
    }

    void ICongestionControl.ReportDelivered(SendGene sendGene)
    {// There is no window. The response has already ended the backoff (SendTransmission.ProcessReceive_Response).
    }

    void ICongestionControl.LossDetected(Netsphere.Core.SendGene sendGene)
    {// The gene is sent again by Process(), as soon as a round trip has passed since it was sent.
        using (this.lockObject.EnterScope())
        {
            if (sendGene.Node is OrderedMultiMap<long, SendGene>.Node node)
            {
                this.genesInFlight.SetNodeKey(node, Mics.FastSystem);
            }
        }
    }

    bool ICongestionControl.Process(NetSender netSender, long elapsedMics, double elapsedMilliseconds)
    {// lock (ConnectionTerminal.CongestionControlList)
        // Resend
        SendGene? gene;
        using (this.lockObject.EnterScope())
        {// To prevent deadlocks, the lock order for CongestionControl must be the lowest, and it must not acquire locks by calling functions of other classes.
            int addition = 0; // Increment rto (retransmission timeout) to create a small difference.
            while (netSender.CanSend)
            {// Retransmission
                var firstNode = this.genesInFlight.First;
                if (firstNode is null ||
                    firstNode.Key > Mics.FastSystem)
                {
                    break;
                }

                gene = firstNode.Value;
                if (!gene.CanResend)
                {
                    this.genesInFlight.SetNodeKey(firstNode, gene.SentMics + gene.SendTransmission.Connection.MinimumRtt + 1);
                    continue;
                }

                if (!gene.Resend_NotThreadSafe(netSender, addition++))
                {// Cannot send
                    this.ReleaseNode(gene, firstNode);
                }
            }
        }

        return true; // Do not dispose NoCongestionControl as it is shared across the connections.
    }

    void ICongestionControl.AddRtt(int rttMics)
    {
    }

    private void ReleaseNode(SendGene gene, OrderedMultiMap<long, SendGene>.Node node)
    {// using (this.lockObject.EnterScope())
        this.genesInFlight.RemoveNode(node); // Clears the key and the value of the node.
        gene.Node = default;
        if (this.freeNodes.Count < MaxFreeNodes)
        {
            this.freeNodes.Push(node);
        }
    }
}
