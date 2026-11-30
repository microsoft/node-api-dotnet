// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.JavaScript.NodeApi.Runtime;
using static Microsoft.JavaScript.NodeApi.Runtime.JSRuntime;

namespace Microsoft.JavaScript.NodeApi;

public enum JSErrorType { Error, TypeError, RangeError, SyntaxError }

internal record struct JSErrorInfo(string? Message, napi_status Status)
{
    public static unsafe JSErrorInfo GetLastErrorInfo()
    {
        JSValueScope currentScope = JSValueScope.Current;
        currentScope.Runtime.GetLastErrorInfo(
            (napi_env)currentScope,
            out napi_extended_error_info? errorInfo).ThrowIfFailed();
        if (errorInfo == null)
        {
            return new JSErrorInfo(null, napi_status.napi_ok);
        }

        if (errorInfo.Value.error_message != null)
        {
#if NETFRAMEWORK || NETSTANDARD
            string message = PtrToStringUTF8(errorInfo.Value.error_message)!;
#else
            string message = Marshal.PtrToStringUTF8((nint)errorInfo.Value.error_message)!;
#endif
            return new JSErrorInfo(message, errorInfo.Value.error_code);
        }

        return new JSErrorInfo(null, errorInfo.Value.error_code);
    }

#if NETFRAMEWORK || NETSTANDARD
    private static unsafe string? PtrToStringUTF8(byte* ptr)
    {
        if (ptr == null) return null;
        int length = 0;
        while (ptr[length] != 0) length++;
        return Encoding.UTF8.GetString(ptr, length);
    }
#endif
}

public struct JSError
{
    private string? _message = null;
    private readonly JSReference? _errorRef = null;

    private const string ErrorWrapValue = "4bda9e7e-4913-4dbc-95de-891cbf66598e-errorVal";
    private const string DefaultMessage = "Error in native callback";

    public unsafe JSError(
        string? message = null, JSErrorType errorType = JSErrorType.Error, string? code = null)
    {
        // Fatal error instead of exception to avoid stack overflows
        using var fatalScope = new FatalIfFailedScope();

        // We must retrieve the last error info before doing anything else because
        // doing anything else will replace the last error info.
        JSErrorInfo errorInfo = JSErrorInfo.GetLastErrorInfo();

        // A pending JS exception takes precedence over any internal error status.
        if (IsExceptionPending())
        {
            _message = null;
            _errorRef = CreateErrorReference(GetAndClearLastException());
            return;
        }

        var messageBuilder = new StringBuilder();
        if (!string.IsNullOrEmpty(errorInfo.Message))
        {
            messageBuilder.Append(errorInfo.Message);
        }

        if (!string.IsNullOrEmpty(message))
        {
            if (messageBuilder.Length != 0)
            {
                messageBuilder.Append(": ");
            }
            messageBuilder.Append(message);
        }

        if (messageBuilder.Length == 0)
        {
            messageBuilder.Append(DefaultMessage);
        }

        _message = messageBuilder.ToString();
        _errorRef = CreateErrorReference(errorInfo.Status switch
        {
            napi_status.napi_ok => errorType switch
            {
                JSErrorType.TypeError
                  => JSValue.CreateTypeError(ToJSValue(code), (JSValue)_message),
                JSErrorType.RangeError
                  => JSValue.CreateRangeError(ToJSValue(code), (JSValue)_message),
                JSErrorType.SyntaxError
                  => JSValue.CreateSyntaxError(ToJSValue(code), (JSValue)_message),
                _ => JSValue.CreateError(ToJSValue(code), (JSValue)_message),
            },
            napi_status.napi_object_expected or
            napi_status.napi_string_expected or
            napi_status.napi_boolean_expected or
            napi_status.napi_number_expected
              => JSValue.CreateTypeError(ToJSValue(code), (JSValue)_message),
            _ => JSValue.CreateError(ToJSValue(code), (JSValue)_message),
        });

        static JSValue? ToJSValue(string? value)
            => value is not null ? (JSValue)value : (JSValue?)null;
    }

    public JSError(JSValue? error)
    {
        if (error is null)
            return;

        _errorRef = CreateErrorReference(error.Value);
    }

    public JSError(Exception exception)
    {
        if (exception is JSException jsException)
        {
            JSError? error = jsException.Error;
            if (error.HasValue)
            {
                _message = error.Value._message;
                _errorRef = error.Value._errorRef;
                return;
            }
        }

        _message = GetExceptionMessage(exception);
        _errorRef = CreateErrorReference(CreateErrorValueForException(exception, _message));
    }

    public string Message
    {
        get
        {
            if (_message is null && _errorRef is not null)
            {
                try
                {
                    _message = (string?)_errorRef.GetValue()["message"];
                }
                catch
                {
                    // Catch all errors here, because this method may not throw.
                }
            }

            return _message ?? DefaultMessage;
        }
    }

    public readonly JSValue Value
    {
        get
        {
            JSValue? error = _errorRef?.GetValue();
            if (error is JSValue jsError)
            {
                if (jsError.TypeOf() != JSValueType.Object)
                {
                    return jsError;
                }

                // We are checking if the object is wrapped
                if (jsError.HasOwnProperty(ErrorWrapValue))
                {
                    return jsError[ErrorWrapValue];
                }

                return jsError;
            }

            return JSValue.Undefined;
        }
    }

    private static string GetExceptionMessage(Exception exception)
        => (exception as TargetInvocationException)?.InnerException?.Message
            ?? exception.Message;

    private static JSValue CreateErrorValueForException(Exception exception, string message)
    {
        // If the exception is a JSException for an error value, use that error value;
        // otherwise construct a new error value from the exception message.
        JSValue error = (exception as JSException)?.Error?.Value ??
            JSValue.CreateError(code: null, (JSValue)message);

        // A no-context scope is used when initializing the host. In that case, do not attempt
        // to override the stack property, because if initialization fails the scope may not
        // be available for the stack callback.
        if (JSValueScope.Current.ScopeType != JSValueScopeType.NoContext)
        {
            // When running on V8, the `Error.captureStackTrace()` function and `Error.stack`
            // property can be used to add the .NET stack info to the JS error stack.
            JSValue captureStackTrace = JSValue.Global["Error"]["captureStackTrace"];
            if (captureStackTrace.IsFunction())
            {
                // Capture the stack trace of the .NET exception, which will be combined with
                // the JS stack trace when requested.
                JSValue dotnetStack = exception.StackTrace?.Replace("\r", string.Empty)
                    ?? string.Empty;

                // Capture the current JS stack trace as an object.
                // Defer formatting the stack as a string until requested.
                JSObject jsStack = new();
                captureStackTrace.Call(default, jsStack);

                // Override the `stack` property of the JS Error object, and add private
                // properties that the overridden property getter uses to construct the stack.
                error.DefineProperties(
                    JSPropertyDescriptor.AccessorProperty(
                        "stack", GetErrorStack, setter: null, JSPropertyAttributes.DefaultProperty),
                    JSPropertyDescriptor.DataProperty("__dotnetStack", dotnetStack),
                    JSPropertyDescriptor.DataProperty("__jsStack", jsStack));
            }
        }

        return error;
    }

    public readonly void ThrowError()
    {
        if (_errorRef is null)
            return;

        using var scope = new JSValueScope(JSValueScopeType.Handle);

        if (IsExceptionPending())
            throw new JSException(new JSError());

        napi_status status = scope.Runtime.Throw(
            (napi_env)JSValueScope.Current, (napi_value)Value);
        if (status == napi_status.napi_ok)
            return;

        if (status == napi_status.napi_pending_exception)
        {
            // The environment must be terminating as we checked earlier and there
            // was no pending exception. In this case continuing will result
            // in a fatal error and there is nothing the author has done incorrectly
            // in their code that is worth flagging through a fatal error
            return;
        }

        throw new JSException("Failed to throw JS Error. Status: " + status);
    }

    /// <summary>
    /// Throws a JS error for a .NET exception.
    /// </summary>
    /// <remarks>
    /// Requires a current <see cref="JSValueScope" />, but does NOT require a current
    /// <see cref="Interop.JSRuntimeContext" />, so it can be safely used from "no-context"
    /// callbacks.
    /// </remarks>
    public static void ThrowError(Exception exception)
    {
        JSRuntime runtime = JSValue.GetCurrentRuntime(out napi_env env);

        // If an exception is already pending, it will be propagated by Node when this callback
        // returns. This also covers a terminating environment, where attempting any additional
        // N-API work while constructing an error can throw out of the native callback boundary.
        if (HasPendingExceptionOrIsClosing(runtime, env))
        {
            return;
        }

        string message = GetExceptionMessage(exception);
        JSValue error;
        try
        {
            // Do not construct a JSError object here, because that would require a runtime context.
            using var fatalScope = new FatalIfFailedScope();
            error = CreateErrorValueForException(exception, message);
        }
        catch (JSException)
        {
            // Termination may begin after the check above, causing any of the N-API operations used
            // to construct or augment the JS Error object to fail. Fall back to the direct runtime
            // error API, which does not require creating or inspecting any JS values.
            napi_status fallbackStatus = runtime.ThrowError(env, code: null, message);
            if (fallbackStatus == napi_status.napi_ok ||
                fallbackStatus == napi_status.napi_pending_exception ||
                fallbackStatus == napi_status.napi_closing)
            {
                return;
            }

            throw;
        }

        napi_status status = runtime.Throw(env, (napi_value)error);

        if (status != napi_status.napi_ok &&
            status != napi_status.napi_pending_exception &&
            status != napi_status.napi_closing)
        {
            throw new JSException(
                $"Failed to throw JS Error. Status: {status}\n{message}");
        }
    }

    private static bool HasPendingExceptionOrIsClosing(JSRuntime runtime, napi_env env)
    {
        // Use the raw runtime API instead of IsExceptionPending(), because ThrowIfFailed() would
        // attempt to construct another JSError while this error-reporting path is already failing.
        napi_status status = runtime.IsExceptionPending(env, out bool isPending);
        return (status == napi_status.napi_ok && isPending) ||
            status == napi_status.napi_pending_exception ||
            status == napi_status.napi_closing;
    }

    public static void ThrowError(string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowError(env, code: null, message);

    public static void ThrowError(string code, string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowError(env, code, message);

    public static void ThrowTypeError(string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowTypeError(env, code: null, message);

    public static void ThrowTypeError(string code, string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowTypeError(env, code, message);

    public static void ThrowRangeError(string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowRangeError(env, code: null, message);

    public static void ThrowRangeError(string code, string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowRangeError(env, code, message);

    public static void ThrowSyntaxError(string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowSyntaxError(env, code: null, message);

    public static void ThrowSyntaxError(string code, string message)
        => JSValue.GetCurrentRuntime(out napi_env env).ThrowSyntaxError(env, code, message);

    /// <summary>
    /// Gets a JS error stack trace that also includes a .NET stack trace,
    /// when the error was thrown via <see cref="ThrowError(Exception)"/>
    /// </summary>
    private static JSValue GetErrorStack(JSCallbackArgs args)
    {
        // Get the error type name and message from the current object.
        string name = (string)args.ThisArg["constructor"]["name"];
        string message = (string)args.ThisArg["message"];

        // Get the separate .NET and JS stacks that were stashed by `ThrowError()`.
        string dotnetStack = (string)args.ThisArg["__dotnetStack"];
        string jsStack = (string)args.ThisArg["__jsStack"]["stack"];

        // The first line is the error type name which was not captured on the private stack object.
        int firstLineEnd = jsStack.IndexOf('\n');
        if (firstLineEnd >= 0)
        {
            jsStack = jsStack.Substring(firstLineEnd + 1);
        }
        else
        {
            jsStack = "";
        }

        // Normalize indentation to 4 spaces, as used by JS. (.NET traces indent with 3 spaces.)
        if (jsStack.StartsWith("    at ", StringComparison.Ordinal))
        {
            dotnetStack = dotnetStack.Replace("   at ", "    at ");
        }

        return $"{name}: {message}\n{dotnetStack}{(jsStack.Length > 0 ? '\n' : "")}{jsStack}";
    }

    [DoesNotReturn]
    public static void Fatal(string message,
                             [CallerMemberName] string memberName = "",
                             [CallerFilePath] string sourceFilePath = "",
                             [CallerLineNumber] int sourceLineNumber = 0)
        => JSValueScope.CurrentRuntime.FatalError(
            $"{memberName} at {sourceFilePath}:{sourceLineNumber}", message);

    private static JSReference CreateErrorReference(JSValue error)
    {
        // Attempting to create a reference on the error object.
        // If it's not a Object/Function/Symbol, this call will return an error status.
        if (JSReference.TryCreateReference(error, isWeak: false, out JSReference? errorRef))
        {
            return errorRef!;
        }

        using var fataScope = new FatalIfFailedScope();

        // Wrap error value
        JSValue wrappedErrorObj = JSValue.CreateObject();
        wrappedErrorObj.DefineProperties(
            new JSPropertyDescriptor(ErrorWrapValue, value: error));

        return new JSReference(wrappedErrorObj);
    }

    /// <summary>
    /// Converts ThrowIfFailed to FatalIfFailed in that scope.
    /// </summary>
    public ref struct FatalIfFailedScope
    {
        private readonly bool _previousIsFatal = false;
        private bool _isDisposed = false;

#pragma warning disable IDE0032 // Use auto property
        [ThreadStatic] private static bool s_isFatal;
#pragma warning restore IDE0032

        public static bool IsFatal => s_isFatal;

        public FatalIfFailedScope()
        {
            _previousIsFatal = s_isFatal;
            s_isFatal = true;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            s_isFatal = _previousIsFatal;
        }
    }

    public static bool IsExceptionPending() => JSValue.GetCurrentRuntime(out napi_env env)
        .IsExceptionPending(env, out bool result).ThrowIfFailed(result);

    public static JSValue GetAndClearLastException() => JSValue.GetCurrentRuntime(out napi_env env)
        .GetAndClearLastException(env, out napi_value result).ThrowIfFailed(result);
}
