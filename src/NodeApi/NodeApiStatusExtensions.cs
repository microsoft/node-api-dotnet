// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.JavaScript.NodeApi.Runtime;
using static Microsoft.JavaScript.NodeApi.Runtime.JSRuntime;
using static Microsoft.JavaScript.NodeApi.Runtime.NodejsRuntime;

namespace Microsoft.JavaScript.NodeApi;

public static class NodeApiStatusExtensions
{
    [StackTraceHidden]
    public static void FatalIfFailed([DoesNotReturnIf(true)] this napi_status status,
                                     string? message = null,
                                     [CallerMemberName] string memberName = "",
                                     [CallerFilePath] string sourceFilePath = "",
                                     [CallerLineNumber] int sourceLineNumber = 0)
    {
        if (status == napi_status.napi_ok)
        {
            return;
        }

        if (string.IsNullOrEmpty(message))
        {
            message = status.ToString();
        }

        JSError.Fatal(message!, memberName, sourceFilePath, sourceLineNumber);
    }

    [StackTraceHidden]
    public static void ThrowIfFailed([DoesNotReturnIf(true)] this napi_status status,
                                     [CallerMemberName] string memberName = "",
                                     [CallerFilePath] string sourceFilePath = "",
                                     [CallerLineNumber] int sourceLineNumber = 0)
    {
        if (status == napi_status.napi_ok)
            return;

        if (JSError.FatalIfFailedScope.IsFatal)
        {
            // Avoid recursively constructing a JSError when error construction itself fails
            // during teardown. The original pending exception is still captured outside this scope.
            if (status is napi_status.napi_pending_exception or napi_status.napi_closing)
                throw new JSException($"Failed Node-API call with status {status}.");

            JSError.Fatal(
                "Failed while handling error", memberName, sourceFilePath, sourceLineNumber);
        }

        throw new JSException(
            new JSError($"Error in {memberName} at {sourceFilePath}:{sourceLineNumber}"));
    }

    // Throw if status is not napi_ok. Otherwise, return the provided value.
    // This function helps writing compact wrappers for the interop calls.
    [StackTraceHidden]
    public static T ThrowIfFailed<T>(this napi_status status,
                                     T value,
                                     [CallerMemberName] string memberName = "",
                                     [CallerFilePath] string sourceFilePath = "",
                                     [CallerLineNumber] int sourceLineNumber = 0)
    {
        status.ThrowIfFailed(memberName, sourceFilePath, sourceLineNumber);
        return value;
    }

    [StackTraceHidden]
    public static void ThrowIfFailed([DoesNotReturnIf(true)] this NodeEmbeddingStatus status,
                                     [CallerMemberName] string memberName = "",
                                     [CallerFilePath] string sourceFilePath = "",
                                     [CallerLineNumber] int sourceLineNumber = 0)
    {
        if (status == NodeEmbeddingStatus.OK)
            return;
        throw new JSException($"""
            Error in {memberName} at {sourceFilePath}:{sourceLineNumber}
            {NodeEmbedding.JSRuntime.EmbeddingGetLastErrorMessage()}
            """);
    }
}

