// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.JavaScript.NodeApi.Runtime;

using System;
#if NETFRAMEWORK
using System.Diagnostics;
using System.Runtime.InteropServices;
#endif
using System.Threading;

/// <summary>
/// Records the process's one Node.js platform where every copy of this library in the process
/// can find it.
/// </summary>
/// <remarks>
/// Static fields are not enough for that: each .NET Framework AppDomain, and each
/// AssemblyLoadContext that loads its own copy of this assembly, has its own.
/// </remarks>
internal static class NodeEmbeddingProcessPlatform
{
    private const string DataName = "Microsoft.JavaScript.NodeApi.NodeEmbeddingPlatform";

    /// <summary>
    /// Gets the platform and the handle of the library it was created from, or null if no
    /// platform was created in the process. The platform is zero after it was deleted.
    /// </summary>
    /// <remarks>Call this, and <see cref="Set" />, while holding <see cref="Lock" />.</remarks>
    public static (nint Platform, nint LibNode)? Get()
        => ProcessData.GetData(DataName) is long[] data ? ((nint)data[0], (nint)data[1]) : null;

    public static void Set(nint platform, nint libnode)
        => ProcessData.SetData(DataName, new long[] { platform, libnode });

#if NETFRAMEWORK
    private static readonly AppDomain s_defaultDomain = GetDefaultDomain();

    /// <summary>
    /// The default AppDomain is never unloaded, so it keeps its data as long as the process.
    /// </summary>
    private static AppDomain ProcessData => s_defaultDomain;

    private static AppDomain GetDefaultDomain()
    {
        if (AppDomain.CurrentDomain.IsDefaultAppDomain()) return AppDomain.CurrentDomain;

        var host = (ICorRuntimeHost)RuntimeEnvironment.GetRuntimeInterfaceAsObject(
            new Guid("CB2F6723-AB3A-11D2-9C40-00C04FA30A3E"), typeof(ICorRuntimeHost).GUID);
        host.GetDefaultDomain(out object domain);
        return (AppDomain)domain;
    }

    /// <summary>
    /// Takes the lock that all AppDomains in the process share. It may be taken recursively.
    /// </summary>
    public static LockScope Lock()
    {
        using Process process = Process.GetCurrentProcess();
        Mutex mutex = new(initiallyOwned: false, $"{DataName}.{process.Id}");
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // The mutex is owned by this thread now.
        }
        return new LockScope(mutex);
    }

    public readonly struct LockScope(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    [ComImport]
    [Guid("CB2F6722-AB3A-11D2-9C40-00C04FA30A3E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICorRuntimeHost
    {
        // Only GetDefaultDomain is called. The others hold their places in the vtable.
        void CreateLogicalThreadState();
        void DeleteLogicalThreadState();
        void SwitchInLogicalThreadState();
        void SwitchOutLogicalThreadState();
        void LocksHeldByLogicalThread();
        void MapFile();
        void GetConfiguration();
        void Start();
        void Stop();
        void CreateDomain();
        void GetDefaultDomain([MarshalAs(UnmanagedType.IUnknown)] out object domain);
    }
#else
    /// <summary>
    /// There is one AppDomain, shared by all AssemblyLoadContexts.
    /// </summary>
    private static AppDomain ProcessData => AppDomain.CurrentDomain;

    /// <summary>
    /// Takes the lock that all AssemblyLoadContexts in the process share. It may be taken
    /// recursively.
    /// </summary>
    public static LockScope Lock()
    {
        Monitor.Enter(AppDomain.CurrentDomain);
        return default;
    }

    public readonly struct LockScope : IDisposable
    {
        public void Dispose() => Monitor.Exit(AppDomain.CurrentDomain);
    }
#endif
}
