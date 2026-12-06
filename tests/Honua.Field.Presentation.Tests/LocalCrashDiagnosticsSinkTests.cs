// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Presentation.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Honua.Field.Presentation.Tests;

public class LocalCrashDiagnosticsSinkTests
{
    private sealed class ThrowingLogger : ILogger<LocalCrashDiagnosticsSink>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new InvalidOperationException("logger failed");
    }

    private sealed class RecordingLogger : ILogger<LocalCrashDiagnosticsSink>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception, formatter(state, exception)));
    }

    [Fact]
    public void RecordException_writes_scrubbed_json_lines_and_logs_by_severity()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"honua-crash-test-{Guid.NewGuid():N}");
        var logPath = Path.Combine(dir, "crash.log");
        try
        {
            var logger = new RecordingLogger();
            var sink = new LocalCrashDiagnosticsSink(logPath, logger);

            sink.RecordException(
                "UnobservedTaskException",
                new InvalidOperationException("Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig failed"));
            sink.RecordException(
                "UnhandledException",
                exception: null,
                rawExceptionObject: "non-exception-crash",
                isTerminating: true);

            Assert.Equal(2, logger.Entries.Count);
            Assert.Equal(LogLevel.Error, logger.Entries[0].Level);
            Assert.Equal(LogLevel.Critical, logger.Entries[1].Level);
            Assert.All(logger.Entries, entry => Assert.Null(entry.Exception));
            Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", logger.Entries[0].Message);

            var lines = File.ReadAllLines(logPath);
            Assert.Equal(2, lines.Length);

            using var first = JsonDocument.Parse(lines[0]);
            Assert.Equal("UnobservedTaskException", first.RootElement.GetProperty("Source").GetString());
            Assert.False(first.RootElement.GetProperty("IsTerminating").GetBoolean());
            Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", first.RootElement.GetProperty("Message").GetString());

            using var second = JsonDocument.Parse(lines[1]);
            Assert.Equal("UnhandledException", second.RootElement.GetProperty("Source").GetString());
            Assert.True(second.RootElement.GetProperty("IsTerminating").GetBoolean());
            Assert.Equal("non-exception-crash", second.RootElement.GetProperty("Message").GetString());
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void RecordException_rotates_oversized_log_and_never_throws_on_logger_or_io_error()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"honua-crash-rot-{Guid.NewGuid():N}");
        var logPath = Path.Combine(dir, "crash.log");
        try
        {
            var sink = new LocalCrashDiagnosticsSink(logPath, new ThrowingLogger(), maxFileBytes: 128);
            sink.RecordException("UnobservedTaskException", new InvalidOperationException(new string('x', 200)));
            sink.RecordException("UnobservedTaskException", new InvalidOperationException("second"));

            Assert.True(File.Exists(logPath));
            Assert.True(File.Exists(logPath + ".1"));
            Assert.Single(File.ReadAllLines(logPath));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
