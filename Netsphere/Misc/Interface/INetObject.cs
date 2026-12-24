// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Notifies a class marked with <see cref="NetObjectAttribute"/> that its connection has ended.
/// </summary>
/// <remarks>Prefer this interface to <see cref="IDisposable"/>: the service provider keeps disposable service objects until the application ends.</remarks>
public interface INetObject
{
    /// <summary>
    /// Called when this service is disabled or its connection context is disposed.
    /// </summary>
    /// <remarks>A shared implementation may receive this callback from multiple connections.</remarks>
    void OnConnectionClosed();
}
