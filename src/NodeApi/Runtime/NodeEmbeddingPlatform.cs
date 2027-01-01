// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.JavaScript.NodeApi.Runtime;

using System;
using static NodeEmbedding;
using static NodejsRuntime;

/// <summary>
/// Manages a Node.js platform instance, provided by `libnode`.
/// </summary>
/// <remarks>
/// Only one Node.js platform instance can be created per process. Once the platform is disposed,
/// another platform instance cannot be re-initialized. One or more
/// <see cref="NodeEmbeddingThreadRuntime" /> instances may be created using the platform.
/// Use <see cref="GetOrCreate" /> where another .NET Framework AppDomain or AssemblyLoadContext in
/// the process might have created it already.
/// </remarks>
public sealed class NodeEmbeddingPlatform : IDisposable
{
    private readonly node_embedding_platform _platform;
    private bool _isShared; // A shared platform is not deleted: others may be using it.

    public static explicit operator node_embedding_platform(NodeEmbeddingPlatform platform)
        => platform._platform;

    /// <summary>
    /// Initializes the Node.js platform.
    /// </summary>
    /// <param name="settings">Optional platform settings.</param>
    /// <exception cref="InvalidOperationException">A Node.js platform instance has already been
    /// loaded in the current process.</exception>
    public NodeEmbeddingPlatform(NodeEmbeddingPlatformSettings? settings)
    {
        using var processLock = NodeEmbeddingProcessPlatform.Lock();
        if (Current != null || NodeEmbeddingProcessPlatform.Get() != null)
        {
            throw new InvalidOperationException(
                "Only one Node.js platform instance per process is allowed.");
        }
        Initialize(settings?.LibNodePath);

        using FunctorRef<node_embedding_platform_configure_callback> functorRef =
            CreatePlatformConfigureFunctorRef(settings?.CreateConfigurePlatformCallback());
        NodeEmbedding.JSRuntime.EmbeddingCreatePlatform(
            settings?.Args ?? new string[] { "node" },
            functorRef.Callback,
            functorRef.Data,
            out _platform)
            .ThrowIfFailed();
        Current = this;
        NodeEmbeddingProcessPlatform.Set(_platform.Handle, LibNodeHandle);
    }

    /// <summary>
    /// Attaches to the platform that another copy of this library created in the process.
    /// </summary>
    private NodeEmbeddingPlatform(nint platform, nint libnode)
    {
        Initialize(libnode);
        _platform = new node_embedding_platform(platform);
        Current = this;
    }

    /// <summary>
    /// Gets the Node.js platform of the current process, creating it if there is none yet.
    /// </summary>
    /// <param name="settings">Optional platform settings. They are used only if the platform is
    /// created by this call.</param>
    /// <returns>The platform, which lasts as long as the process: disposing it has no effect.
    /// </returns>
    /// <remarks>
    /// Unlike <see cref="Current" />, this finds a platform that was created in another .NET
    /// Framework AppDomain or AssemblyLoadContext, even one that has been unloaded. Each of them
    /// must dispose the runtimes it created before it is unloaded.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The platform of the current process was
    /// disposed.</exception>
    public static NodeEmbeddingPlatform GetOrCreate(NodeEmbeddingPlatformSettings? settings = null)
    {
        using var processLock = NodeEmbeddingProcessPlatform.Lock();
        (nint Platform, nint LibNode)? existing = NodeEmbeddingProcessPlatform.Get();
        if (existing?.Platform == 0)
        {
            throw new InvalidOperationException(
                "The Node.js platform instance of this process was disposed.");
        }

        NodeEmbeddingPlatform platform = Current ??
            (existing is { } found ? new(found.Platform, found.LibNode) : new(settings));
        platform._isShared = true;
        return platform;
    }

    public node_embedding_platform Handle => _platform;

    /// <summary>
    /// Gets a value indicating whether the current platform has been disposed.
    /// </summary>
    public bool IsDisposed { get; private set; }

    /// <summary>
    /// Gets the Node.js platform instance that was created or attached to in the current AppDomain
    /// or AssemblyLoadContext, or null if there is none.
    /// </summary>
    public static NodeEmbeddingPlatform? Current { get; private set; }

    /// <summary>
    /// Disposes the platform. After disposal, another platform instance may not be initialized
    /// in the current process. This has no effect on a platform that <see cref="GetOrCreate" /> has
    /// returned.
    /// </summary>
    public void Dispose()
    {
        using var processLock = NodeEmbeddingProcessPlatform.Lock();
        if (IsDisposed || _isShared) return;
        IsDisposed = true;
        NodeEmbeddingProcessPlatform.Set(0, LibNodeHandle);
        NodeEmbedding.JSRuntime.EmbeddingDeletePlatform(_platform);
    }

    /// <summary>
    /// Creates a new Node.js embedding runtime with a dedicated main thread.
    /// </summary>
    /// <param name="baseDir">Optional directory that is used as the base directory when resolving
    /// imported modules, and also as the value of the global `__dirname` property. If unspecified,
    /// importing modules is not enabled and `__dirname` is undefined.</param>
    /// <param name="settings">Optional runtime settings.</param>
    /// <returns>A new <see cref="NodeEmbeddingThreadRuntime" /> instance.</returns>
    public NodeEmbeddingThreadRuntime CreateThreadRuntime(
        string? baseDir = null,
        NodeEmbeddingRuntimeSettings? settings = null)
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(NodeEmbeddingPlatform));

        return new NodeEmbeddingThreadRuntime(this, baseDir, settings);
    }

    public unsafe string[] GetParsedArgs()
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(NodeEmbeddingPlatform));

        int argc = 0;
        nint argv = 0;
        NodeEmbedding.JSRuntime.EmbeddingPlatformGetParsedArgs(
            _platform, (nint)(&argc), (nint)(&argv), 0, 0).ThrowIfFailed();
        return Utf8StringArray.ToStringArray(argv, argc);
    }

    public unsafe string[] GetRuntimeParsedArgs()
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(NodeEmbeddingPlatform));

        int argc = 0;
        nint argv = 0;
        NodeEmbedding.JSRuntime.EmbeddingPlatformGetParsedArgs(
            _platform, 0, 0, (nint)(&argc), (nint)(&argv)).ThrowIfFailed();
        return Utf8StringArray.ToStringArray(argv, argc);
    }
}
