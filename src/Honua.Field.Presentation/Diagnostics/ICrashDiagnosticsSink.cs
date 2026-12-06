// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Presentation.Diagnostics;

/// <summary>
/// Release-safe diagnostics sink for unobserved task exceptions and unhandled
/// domain exceptions. Implementations must never throw back into global crash
/// handlers.
/// </summary>
public interface ICrashDiagnosticsSink
{
    /// <summary>Records an unhandled or unobserved exception.</summary>
    /// <param name="source">Originating hook (e.g. <c>UnobservedTaskException</c> or <c>UnhandledException</c>).</param>
    /// <param name="exception">The exception instance, when available.</param>
    /// <param name="rawExceptionObject">Fallback object when <see cref="AppDomain.UnhandledException"/> delivers a non-exception payload.</param>
    /// <param name="isTerminating">Whether the runtime reports the process is terminating.</param>
    void RecordException(string source, Exception? exception, object? rawExceptionObject = null, bool isTerminating = false);
}
