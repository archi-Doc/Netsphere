// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Responder;

namespace Netsphere.Relay;

/// <summary>
/// Provides relays to the owner of a key. To enable it, register it with <c>context.Services.AddSingleton&lt;IRelayControl, CertificateRelayControl&gt;()</c> and call <see cref="SetCertificatePublicKey(SignaturePublicKey)"/>.
/// </summary>
public class CertificateRelayControl : IRelayControl
{
    /// <summary>
    /// A shared instance. Prefer registering this class as <see cref="IRelayControl"/> in the service collection.
    /// </summary>
    public static readonly IRelayControl Instance = new CertificateRelayControl();

    private volatile CertificateKey certificateKey = new(default);

    private sealed class CertificateKey(SignaturePublicKey publicKey)
    {
        public SignaturePublicKey PublicKey { get; } = publicKey;
    }

    private class CreateRelayResponder : AsyncResponder<CertificateToken<AssignRelayBlock>, AssignRelayResponse>
    {
        public CreateRelayResponder(CertificateRelayControl relayControl)
        {
            this.relayControl = relayControl;
        }

        public override NetResultAndValue<AssignRelayResponse> RespondAsync(CertificateToken<AssignRelayBlock> token)
        {
            if (this.ServerConnection.NetTerminal.RelayControl is not CertificateRelayControl ||
                !token.PublicKey.Equals(this.relayControl.CertificatePublicKey) ||
                !token.ValidateAndVerify(this.ServerConnection))
            {
                return new(NetResult.NotAuthenticated);
            }

            var relayAgent = this.ServerConnection.NetTerminal.RelayAgent;
            var relayPoint = this.relayControl.DefaultMaxRelayPoint;
            var retensionMics = this.relayControl.DefaultRelayRetensionMics;
            var result = relayAgent.AddExchange(this.ServerConnection, token.Target, out var innerRelayId, out var outerRelayId, relayPoint);
            var response = new AssignRelayResponse(result, innerRelayId, outerRelayId, relayPoint, retensionMics, this.ServerConnection.NetTerminal.NetStats.OwnNetNode);
            if (result == RelayResult.Success)
            {
                this.ServerConnection.Agreement.MinimumConnectionRetentionMics = retensionMics;
            }

            return new(NetResult.Success, response);
        }

        private readonly CertificateRelayControl relayControl;
    }

    /// <summary>
    /// Gets the maximum number of relays that this node provides (100).
    /// </summary>
    public int MaxRelayExchanges
        => 100;

    /// <summary>
    /// Gets the time after which an unused relay is removed (5 minutes).
    /// </summary>
    public long DefaultRelayRetensionMics
        => Mics.FromMinutes(5);

    /// <summary>
    /// Gets the number of packets that a relay forwards before it is removed (100,000).
    /// </summary>
    public long DefaultMaxRelayPoint
        => 100_000;

    /// <summary>
    /// Gets the minimum interval between packets from unknown nodes (20 milliseconds).
    /// </summary>
    public long DefaultRestrictedIntervalMics
        => 20_000;

    /// <summary>
    /// Gets the public key whose owner can request relays. No relays are provided until it is set.
    /// </summary>
    public SignaturePublicKey CertificatePublicKey => this.certificateKey.PublicKey;

    /// <inheritdoc/>
    public void RegisterResponder(ResponderControl responders)
    {
        responders.Register(new CreateRelayResponder(this));
    }

    /// <summary>
    /// Sets the public key whose owner can request relays from this node.
    /// </summary>
    /// <param name="publicKey">The public key that verifies the signature of the requests.</param>
    public void SetCertificatePublicKey(SignaturePublicKey publicKey)
    {
        // Publish the 32-byte key atomically while allocation requests may be verifying it.
        this.certificateKey = new(publicKey);
    }
}
