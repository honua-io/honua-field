// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Field.Presentation.Diagnostics;

/// <summary>
/// Release-safe crash diagnostics sink that logs through <see cref="ILogger"/> and
/// appends secret-scrubbed, size-bounded JSON-lines entries to a local diagnostics
/// file. Never throws to callers.
/// </summary>
public sealed class LocalCrashDiagnosticsSink : ICrashDiagnosticsSink
{
    /// <summary>Default cap on the local crash log file size before rotating (256 KiB).</summary>
    public const long DefaultMaxFileBytes = 256 * 1024;

    private readonly string _logPath;
    private readonly long _maxFileBytes;
    private readonly ILogger<LocalCrashDiagnosticsSink> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();

    /// <summary>Creates a local crash diagnostics sink writing to <paramref name="logPath"/>.</summary>
    /// <param name="logPath">Path to the local JSON-lines diagnostics file.</param>
    /// <param name="logger">Optional structured logger.</param>
    /// <param name="timeProvider">Optional clock (defaults to <see cref="TimeProvider.System"/>).</param>
    /// <param name="maxFileBytes">Maximum file size in bytes before rotating to a backup.</param>
    public LocalCrashDiagnosticsSink(
        string logPath,
        ILogger<LocalCrashDiagnosticsSink>? logger = null,
        TimeProvider? timeProvider = null,
        long maxFileBytes = DefaultMaxFileBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFileBytes);
        _logPath = logPath;
        _maxFileBytes = maxFileBytes;
        _logger = logger ?? NullLogger<LocalCrashDiagnosticsSink>.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Path to the local diagnostics log file.</summary>
    public string LogPath => _logPath;

    /// <inheritdoc />
    public void RecordException(string source, Exception? exception, object? rawExceptionObject = null, bool isTerminating = false)
    {
        var effectiveSource = string.IsNullOrWhiteSpace(source) ? "Unknown" : source;
        var exceptionType = exception?.GetType().FullName
            ?? rawExceptionObject?.GetType().FullName
            ?? "Unknown";
        var rawMessage = exception?.Message ?? rawExceptionObject?.ToString() ?? string.Empty;
        var scrubbedMessage = SecretScrubber.Scrub(rawMessage) ?? string.Empty;
        var scrubbedStack = SecretScrubber.Scrub(exception?.ToString());

        try
        {
            // Log scrubbed text only; never forward the raw Exception object to logging
            // providers that might render unredacted exception messages or inner exceptions.
            if (isTerminating)
            {
                _logger.LogCritical(
                    "Fatal unhandled exception from {Source} ({ExceptionType}): {Message} {Details}",
                    effectiveSource, exceptionType, scrubbedMessage, scrubbedStack);
            }
            else
            {
                _logger.LogError(
                    "Unhandled exception from {Source} ({ExceptionType}): {Message} {Details}",
                    effectiveSource, exceptionType, scrubbedMessage, scrubbedStack);
            }
        }
        catch
        {
            // Logging failures must never escape a global exception hook.
        }

        try
        {
            var payload = JsonSerializer.Serialize(new CrashDiagnosticEntry(
                _timeProvider.GetUtcNow(),
                effectiveSource,
                isTerminating,
                exceptionType,
                scrubbedMessage,
                scrubbedStack));

            lock (_gate)
            {
                var directory = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                RotateIfOversized();
                File.AppendAllText(_logPath, payload + Environment.NewLine);
            }
        }
        catch
        {
            // Disk-full or sandbox I/O failures must never crash the exception handler.
        }
    }

    private void RotateIfOversized()
    {
        if (!File.Exists(_logPath))
        {
            return;
        }

        var info = new FileInfo(_logPath);
        if (info.Length < _maxFileBytes)
        {
            return;
        }

        var backupPath = _logPath + ".1";
        File.Move(_logPath, backupPath, overwrite: true);
    }

    private sealed record CrashDiagnosticEntry(
        DateTimeOffset TimestampUtc,
        string Source,
        bool IsTerminating,
        string ExceptionType,
        string Message,
        string? Details);
}
