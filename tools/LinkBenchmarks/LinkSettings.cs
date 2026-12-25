// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using xUnitTest.NetsphereTest;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// The properties of an emulated link. Each direction has them.
/// </summary>
/// <param name="Delay">The delay in milliseconds. The round-trip time is twice as long.</param>
/// <param name="Loss">The ratio of the datagrams that are lost, or that start a burst of losses.</param>
/// <param name="Burst">The average length of a burst of losses in milliseconds. 0: the losses are independent.</param>
/// <param name="Rate">The rate in bytes per second. 0: not limited.</param>
/// <param name="Queue">How long a datagram may wait for a limited link, in milliseconds.</param>
/// <param name="Jitter">The upper limit of the random delay that is added to each datagram, in milliseconds.</param>
/// <param name="Duplicate">The ratio of the datagrams that are delivered twice.</param>
internal sealed record LinkSettings(int Delay, double Loss = 0, int Burst = 0, int Rate = 0, int Queue = 100, int Jitter = 0, double Duplicate = 0)
{
    /// <summary>
    /// Sets the properties of the link except <see cref="Delay"/>, which is already set when the connection is created.
    /// </summary>
    /// <param name="link">The link.</param>
    public void Apply(NetworkLink link)
    {
        link.LossRatio = this.Loss;
        link.LossBurstMilliseconds = this.Burst;
        link.BytesPerSecond = this.Rate;
        link.QueueMilliseconds = this.Queue;
        link.JitterMilliseconds = this.Jitter;
        link.DuplicateRatio = this.Duplicate;
    }

    public override string ToString()
    {
        var sb = new StringBuilder($"RTT {this.Delay * 2} ms");
        if (this.Loss > 0)
        {
            sb.Append($", loss {this.Loss * 100:0.#}%");
        }

        if (this.Burst > 0)
        {
            sb.Append($" x {this.Burst} ms");
        }

        if (this.Rate > 0)
        {
            sb.Append($", {this.Rate / 1000} KB/s, queue {this.Queue} ms");
        }

        if (this.Jitter > 0)
        {
            sb.Append($", jitter {this.Jitter} ms");
        }

        if (this.Duplicate > 0)
        {
            sb.Append($", duplicates {this.Duplicate * 100:0.#}%");
        }

        return sb.ToString();
    }
}
