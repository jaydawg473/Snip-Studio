#nullable enable
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    // WorkerGate serializes the whole capture including post-processing.
    // Idle retirement takes the same gate so it can never race a request.
    private static RecognitionWorker? activeWorker;
    private static readonly Timer IdleTimer = new(_ => RetireIfIdle(), null, Timeout.Infinite, Timeout.Infinite);
    private static long lastRelease;
    private const int IdleMilliseconds = 4000;

    private static void RetireIfIdle()
    {
        if (!WorkerGate.Wait(0)) return;
        try
        {
            if (activeWorker == null) return;
            long remaining = IdleMilliseconds - (Environment.TickCount64 - lastRelease);
            if (remaining > 0) IdleTimer.Change(remaining, Timeout.Infinite);
            else DiscardWorker();
        }
        finally { WorkerGate.Release(); }
    }

    private static void ReleaseWorker()
    {
        if (activeWorker != null)
        {
            lastRelease = Environment.TickCount64;
            IdleTimer.Change(IdleMilliseconds, Timeout.Infinite);
        }
        WorkerGate.Release();
    }

    private static void DiscardWorker()
    {
        var stale = activeWorker;
        activeWorker = null;
        stale?.Dispose();
    }

    private static ProcessStartInfo WorkerStart(string root, string host)
    {
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        OfflineWorkerEnvironment.Configure(start);
        start.ArgumentList.Add(Path.Combine(root, "worker.cjs"));
        return start;
    }

    private static async Task<T?> ReadSessionAsync<T>(string root, string host, byte[] request,
        CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        if (activeWorker is { } existing && (existing.Expired || existing.Root != root || existing.Host != host))
            DiscardWorker();
        // Only retry a broken, previously used pipe. A canceled request or
        // malformed result cannot be consumed by the next capture.
        bool canRetry = activeWorker != null;
        while (true)
        {
            activeWorker ??= new RecognitionWorker(root, host, token);
            try { return await activeWorker.ReadAsync<T>(request, token).ConfigureAwait(false); }
            catch (IOException) when (canRetry && !token.IsCancellationRequested)
            {
                DiscardWorker();
                canRetry = false;
            }
            catch
            {
                DiscardWorker();
                throw;
            }
        }
    }

    internal static int ReplyLength(ReadOnlySpan<byte> header)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        return length is > 0 and <= MaximumOutput ? length :
            throw new IOException("Unexpected local OCR response size.");
    }

    private sealed class RecognitionWorker : IDisposable
    {
        private readonly Process process;
        private readonly IDisposable lease;
        private readonly long created = Environment.TickCount64;
        private int requests;
        internal string Root { get; }
        internal string Host { get; }
        // Bound retained WASM memory even on continuous batch work.
        internal bool Expired => requests >= 64 || Environment.TickCount64 - created > 60000 || process.HasExited;

        internal RecognitionWorker(string root, string host, CancellationToken token)
        {
            Root = root;
            Host = host;
            lease = TranslationRuntimeTrust.VerifyAndLockOcr(root, host, token);
            try
            {
                token.ThrowIfCancellationRequested();
                var start = WorkerStart(root, host);
                start.ArgumentList.Add("--session");
                process = Process.Start(start) ?? throw new IOException("The local OCR worker did not start.");
                // Drain diagnostics without retaining error text or image data.
                _ = DrainAsync(process.StandardError.BaseStream);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        private static async Task DrainAsync(Stream error)
        {
            try { await error.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }

        internal async Task<T?> ReadAsync<T>(byte[] request, CancellationToken token) where T : class
        {
            if (request.Length is 0 or > 7340032) throw new IOException("Unexpected local OCR request size.");
            // Synchronous Windows pipe handles may ignore ReadAsync cancellation
            // after the read has begun. Closing our child unblocks that read.
            using var stop = token.Register(static state => ((RecognitionWorker)state!).Stop(), this);
            requests++;
            Stream input = process.StandardInput.BaseStream, output = process.StandardOutput.BaseStream;
            // Serializer emits compact UTF-8 with embedded line breaks escaped.
            await input.WriteAsync(request, token).ConfigureAwait(false);
            await input.WriteAsync(new byte[] { 10 }, token).ConfigureAwait(false);
            await input.FlushAsync(token).ConfigureAwait(false);
            byte[] header = new byte[4];
            await output.ReadExactlyAsync(header, token).ConfigureAwait(false);
            byte[] reply = new byte[ReplyLength(header)];
            await output.ReadExactlyAsync(reply, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(reply, Json);
        }

        private void Stop()
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.Close();
                    if (!process.WaitForExit(350)) Stop();
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Stop();
            }
            finally
            {
                process.Dispose();
                lease.Dispose();
            }
        }
    }
}
