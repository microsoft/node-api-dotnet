// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Reflection;
#if !NETFRAMEWORK
using System.Runtime.Loader;
#endif
using System.Threading;
using Microsoft.JavaScript.NodeApi.Runtime;
using Xunit;

namespace Microsoft.JavaScript.NodeApi.Test;

/// <summary>
/// Tests use of the process's one platform from other AppDomains, or AssemblyLoadContexts, which
/// have their own copies of the library's static fields.
/// </summary>
public class SharedPlatformTests
{
    private readonly NodeEmbeddingPlatform _platform;

    public SharedPlatformTests()
    {
        // The other tests need the platform created with their settings, so create it first.
        _platform = NodejsEmbeddingTests.NodejsPlatform;
    }

    [Fact]
    public void GetOrCreateReturnsCurrentPlatform()
    {
        Assert.Same(_platform, NodeEmbeddingPlatform.GetOrCreate());
        Assert.Same(_platform, NodeEmbeddingPlatform.Current);
    }

    [Fact]
    public void DisposeDoesNotDeleteSharedPlatform()
    {
        NodeEmbeddingPlatform.GetOrCreate().Dispose();

        Assert.False(_platform.IsDisposed);
        Assert.Equal("3", Isolated.EvaluateHere("1 + 2"));
    }

    [Fact]
    public void AttachFromElsewhereInProcess()
    {
        using Isolated isolated = new();
        Assert.Equal("3", isolated.Evaluate("1 + 2"));
        Assert.Equal((long)_platform.Handle.Handle, isolated.GetPlatformHandle());
    }

    [Fact]
    public void AttachAgainAfterUnload()
    {
        for (int i = 0; i < 5; i++)
        {
            using Isolated isolated = new();
            Assert.Equal($"{i}", isolated.Evaluate($"{i}"));
            isolated.DisposePlatform();
        }

        Assert.Equal("3", Isolated.EvaluateHere("1 + 2"));
    }

    [Fact]
    public void AttachConcurrently()
    {
        Isolated[] isolated = Enumerable.Range(0, 4).Select((_) => new Isolated()).ToArray();
        string?[] results = new string?[isolated.Length];
        Thread[] threads = isolated.Select((item, i) => new Thread(() =>
        {
            try
            {
                results[i] = item.Evaluate($"{i}");
            }
            catch (Exception ex)
            {
                results[i] = ex.ToString();
            }
        })).ToArray();

        foreach (Thread thread in threads) thread.Start();
        foreach (Thread thread in threads) thread.Join();
        foreach (Isolated item in isolated) item.Dispose();

        Assert.Equal(new[] { "0", "1", "2", "3" }, results);
    }

    [Fact]
    public void ConstructorFailsElsewhereInProcess()
    {
        using Isolated isolated = new();
        Assert.Equal(nameof(InvalidOperationException), isolated.Construct());
    }

    /// <summary>
    /// Runs code against another copy of the library in this process.
    /// </summary>
    private sealed class Isolated : IDisposable
    {
#if NETFRAMEWORK
        private readonly AppDomain _domain = AppDomain.CreateDomain(
            nameof(SharedPlatformTests), null, AppDomain.CurrentDomain.SetupInformation);

        private object? Invoke(string method, params object[] args)
        {
            var remote = (Remote)_domain.CreateInstanceFromAndUnwrap(
                new Uri(typeof(Remote).Assembly.CodeBase).LocalPath, typeof(Remote).FullName!);
            return remote.Invoke(method, args);
        }

        public void Dispose() => AppDomain.Unload(_domain);
#else
        private readonly Context _context = new();

        private object? Invoke(string method, params object[] args)
            => _context.LoadFromAssemblyPath(typeof(Remote).Assembly.Location)
                .GetType(typeof(Remote).FullName!)!.GetMethod(method)!.Invoke(null, args);

        public void Dispose() { }

        private sealed class Context : AssemblyLoadContext
        {
            protected override Assembly? Load(AssemblyName name)
                => name.Name == typeof(NodeEmbeddingPlatform).Assembly.GetName().Name
                    ? LoadFromAssemblyPath(typeof(NodeEmbeddingPlatform).Assembly.Location) : null;
        }
#endif

        public static string EvaluateHere(string script) => Remote.Evaluate(script);

        public string Evaluate(string script) => (string)Invoke(nameof(Remote.Evaluate), script)!;

        public long GetPlatformHandle() => (long)Invoke(nameof(Remote.GetPlatformHandle))!;

        public string Construct() => (string)Invoke(nameof(Remote.Construct))!;

        public void DisposePlatform() => Invoke(nameof(Remote.DisposePlatform));
    }

    public sealed class Remote : MarshalByRefObject
    {
        public object? Invoke(string method, object[] args)
            => typeof(Remote).GetMethod(method)!.Invoke(null, args);

        public static string Evaluate(string script)
        {
            using NodeEmbeddingThreadRuntime nodejs =
                NodeEmbeddingPlatform.GetOrCreate().CreateThreadRuntime();
            return nodejs.Run(() => (string)JSValue.RunScript($"String({script})"));
        }

        public static long GetPlatformHandle()
            => NodeEmbeddingPlatform.GetOrCreate().Handle.Handle;

        public static void DisposePlatform() => NodeEmbeddingPlatform.GetOrCreate().Dispose();

        public static string Construct()
        {
            try
            {
                _ = new NodeEmbeddingPlatform(null);
                return "created";
            }
            catch (Exception ex)
            {
                return ex.GetType().Name;
            }
        }
    }
}
