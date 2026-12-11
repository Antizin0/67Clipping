using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SixSevenClipping.Models;
using NAudio.Wave;

namespace SixSevenClipping.Services;

public sealed class ReplayEngine : IDisposable
{
    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Process? _ffmpegProcess;
    private string? _bufferDir;
    private bool _audioActive;
    private bool _isRunning;
    private Task? _runnerTask;

    public bool IsRunning => _isRunning;
    public string? FfmpegPath { get; private set; }
    public string? FfprobePath { get; private set; }

    public event Action<string>? StatusChanged;

    public ReplayEngine()
    {
        RefreshFfmpegPath();
    }

    public bool RefreshFfmpegPath()
    {
        FfmpegPath = FindBinary("ffmpeg.exe");
        FfprobePath = FindBinary("ffprobe.exe");
        return !string.IsNullOrWhiteSpace(FfmpegPath);
    }

    public async Task StartAsync(AppConfig config)
    {
        if (_isRunning) return;
        if (!RefreshFfmpegPath() || string.IsNullOrWhiteSpace(FfmpegPath))
        {
            throw new FileNotFoundException("ffmpeg.exe was not found. Install FFmpeg (winget install Gyan.FFmpeg) or place ffmpeg.exe next to 67Clipping.exe.");
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _isRunning = true;

        _bufferDir = Path.Combine(ConfigStore.AppDataDir, "buffer", DateTime.UtcNow.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(_bufferDir);

        _runnerTask = Task.Run(() => RunBufferLoopAsync(config, _bufferDir, ct), ct);
        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (!_isRunning) return;
        _isRunning = false;

        try { _cts?.Cancel(); } catch { }

        var proc = _ffmpegProcess;
        if (proc != null && !proc.HasExited)
        {
            try
            {
                await proc.StandardInput.WriteLineAsync("q");
                await proc.StandardInput.FlushAsync();
                if (!proc.WaitForExit(2000))
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }

        if (_runnerTask != null)
        {
            try { await _runnerTask; } catch { }
        }

        CleanupBufferDir(_bufferDir);
        _bufferDir = null;
        _ffmpegProcess = null;
        StatusChanged?.Invoke("Buffer stopped");
    }

    private async Task RunBufferLoopAsync(AppConfig config, string bufferDir, CancellationToken ct)
    {
        bool useDda = true;

        while (!ct.IsCancellationRequested)
        {
            var startedAt = DateTime.UtcNow;
            WasapiLoopbackCapture? loopback = null;
            NamedPipeServerStream? audioPipe = null;
            CancellationTokenSource? audioCts = null;
            Task? audioTask = null;
            string? pipeName = null;
            string audioArgs = "";
            string audioMap = "";

            try
            {
                if (config.CaptureAudio)
                {
                    try
                    {
                        loopback = new WasapiLoopbackCapture();
                        var wf = loopback.WaveFormat;
                        string pcmFmt = wf.Encoding == WaveFormatEncoding.IeeeFloat ? "f32le" : "s16le";
                        pipeName = $"clip67_audio_{Environment.ProcessId}_{Guid.NewGuid():N}";
                        audioPipe = new NamedPipeServerStream(
                            pipeName,
                            PipeDirection.Out,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous
                        );

                        audioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var queue = new ConcurrentQueue<byte[]>();
                        long queuedBytes = 0;
                        long maxQueuedBytes = wf.AverageBytesPerSecond; // cap at 1s to avoid drift

                        loopback.DataAvailable += (_, e) =>
                        {
                            if (e.BytesRecorded <= 0) return;
                            if (Interlocked.Read(ref queuedBytes) > maxQueuedBytes) return;
                            var copy = new byte[e.BytesRecorded];
                            Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
                            queue.Enqueue(copy);
                            Interlocked.Add(ref queuedBytes, copy.Length);
                        };

                        loopback.StartRecording();
                        audioTask = PumpAudioPipeAsync(audioPipe, wf, queue, () => queuedBytes, delta => Interlocked.Add(ref queuedBytes, delta), audioCts.Token);

                        audioArgs = $"-f {pcmFmt} -ar {wf.SampleRate} -ac {wf.Channels} -i \"\\\\.\\pipe\\{pipeName}\" ";
                        audioMap = "-map 0:v:0 -map 1:a:0 -c:a aac -b:a 160k -ac 2 ";
                        _audioActive = true;
                    }
                    catch
                    {
                        _audioActive = false;
                        try { loopback?.Dispose(); } catch { }
                        try { audioPipe?.Dispose(); } catch { }
                        loopback = null;
                        audioPipe = null;
                        audioArgs = "";
                        audioMap = "-map 0:v:0 ";
                    }
                }
                else
                {
                    _audioActive = false;
                    audioMap = "-map 0:v:0 ";
                }

                int fps = Math.Clamp(config.Fps, 15, 60);
                int gop = fps * 2;
                string scaleFilter = config.TargetHeight > 0
                    ? $",scale=-2:'min({config.TargetHeight},ih)':flags=bilinear"
                    : "";

                string videoInput = useDda
                    ? $"-f lavfi -i \"ddagrab=framerate={fps}:draw_mouse=1,hwdownload,format=bgra{scaleFilter}\" "
                    : $"-f gdigrab -framerate {fps} -draw_mouse 1 -i desktop ";

                string vfArg = useDda
                    ? "-vf \"format=yuv420p\" "
                    : (config.TargetHeight > 0
                        ? $"-vf \"scale=-2:'min({config.TargetHeight},ih)':flags=bilinear,format=yuv420p\" "
                        : "-vf \"format=yuv420p\" ");

                string outPattern = Path.Combine(bufferDir, "seg_%05d.ts");
                string args =
                    $"-hide_banner -loglevel warning -y " +
                    videoInput +
                    audioArgs +
                    audioMap +
                    vfArg +
                    $"-c:v libx264 -preset ultrafast -tune zerolatency -crf 23 -pix_fmt yuv420p -g {gop} -keyint_min {gop} -sc_threshold 0 " +
                    $"-f segment -segment_time 2 -segment_format mpegts -reset_timestamps 1 \"{outPattern}\"";

                var psi = new ProcessStartInfo(FfmpegPath!, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                };

                var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
                _ffmpegProcess = proc;

                StatusChanged?.Invoke(useDda
                    ? $"Buffering ({config.LookbackSeconds}s · DXGI{(_audioActive ? " + Audio" : "")})"
                    : $"Buffering ({config.LookbackSeconds}s · GDI{(_audioActive ? " + Audio" : "")})");

                var stderrTask = proc.StandardError.ReadToEndAsync(ct);
                var pruneTask = PruneOldSegmentsAsync(bufferDir, config, ct);

                await proc.WaitForExitAsync(ct);
                try { await pruneTask; } catch { }

                string errOut = "";
                try { errOut = await stderrTask; } catch { }

                if (!ct.IsCancellationRequested)
                {
                    var ranSeconds = (DateTime.UtcNow - startedAt).TotalSeconds;
                    if (useDda && ranSeconds < 5)
                    {
                        // ddagrab unavailable on this display/session; switch to gdigrab
                        useDda = false;
                        continue;
                    }

                    StatusChanged?.Invoke(string.IsNullOrWhiteSpace(errOut)
                        ? "Buffer restarted after ffmpeg exit"
                        : $"Buffer error: {errOut.Split('\n').FirstOrDefault()?.Trim()}");
                    await Task.Delay(1500, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Buffer error: {ex.Message}");
                try { await Task.Delay(2000, ct); } catch { break; }
            }
            finally
            {
                try { audioCts?.Cancel(); } catch { }
                try { loopback?.StopRecording(); } catch { }
                try { loopback?.Dispose(); } catch { }
                try { audioPipe?.Dispose(); } catch { }
                if (audioTask != null) { try { await audioTask; } catch { } }
                audioCts?.Dispose();
            }
        }

        _isRunning = false;
    }

    private static async Task PumpAudioPipeAsync(
        NamedPipeServerStream pipe,
        WaveFormat wf,
        ConcurrentQueue<byte[]> queue,
        Func<long> getQueuedBytes,
        Action<long> addQueuedBytes,
        CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct);

        int bytesPer20Ms = (wf.AverageBytesPerSecond / 50);
        bytesPer20Ms -= bytesPer20Ms % wf.BlockAlign;
        if (bytesPer20Ms <= 0) bytesPer20Ms = wf.BlockAlign * 960;

        byte[] frame = new byte[bytesPer20Ms];
        byte[]? currentChunk = null;
        int currentOffset = 0;

        var sw = Stopwatch.StartNew();
        long nextTickMs = 20;

        while (!ct.IsCancellationRequested && pipe.IsConnected)
        {
            Array.Clear(frame, 0, frame.Length);
            int filled = 0;

            while (filled < frame.Length)
            {
                if (currentChunk == null || currentOffset >= currentChunk.Length)
                {
                    if (!queue.TryDequeue(out currentChunk))
                    {
                        currentChunk = null;
                        break;
                    }
                    addQueuedBytes(-currentChunk.Length);
                    currentOffset = 0;
                }

                int needed = frame.Length - filled;
                int avail = currentChunk.Length - currentOffset;
                int toCopy = Math.Min(needed, avail);
                Buffer.BlockCopy(currentChunk, currentOffset, frame, filled, toCopy);
                filled += toCopy;
                currentOffset += toCopy;
            }

            try
            {
                await pipe.WriteAsync(frame, 0, frame.Length, ct);
            }
            catch
            {
                break;
            }

            long remaining = nextTickMs - sw.ElapsedMilliseconds;
            if (remaining > 1)
            {
                await Task.Delay((int)remaining, ct);
            }
            nextTickMs += 20;
        }
    }

    private static async Task PruneOldSegmentsAsync(string bufferDir, AppConfig config, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, ct);
                if (!Directory.Exists(bufferDir)) continue;

                int keepCount = Math.Max(4, (int)Math.Ceiling(config.LookbackSeconds / 2.0) + 5);
                var files = new DirectoryInfo(bufferDir)
                    .GetFiles("seg_*.ts")
                    .OrderBy(f => f.Name, StringComparer.Ordinal)
                    .ToList();

                int toDelete = files.Count - keepCount;
                for (int i = 0; i < toDelete; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    public async Task<LocalClip> SaveReplayAsync(AppConfig config)
    {
        if (!_isRunning || string.IsNullOrWhiteSpace(_bufferDir) || !Directory.Exists(_bufferDir))
        {
            throw new InvalidOperationException("Replay buffer is not running.");
        }
        if (string.IsNullOrWhiteSpace(FfmpegPath))
        {
            throw new FileNotFoundException("ffmpeg.exe is not available.");
        }

        // Wait briefly so the current segment boundary settles cleanly
        await Task.Delay(150);

        var allSegments = new DirectoryInfo(_bufferDir)
            .GetFiles("seg_*.ts")
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();

        if (allSegments.Count == 0)
        {
            throw new InvalidOperationException("No buffered video yet—wait a couple seconds after starting the buffer.");
        }

        // Exclude newest active segment if we have at least 2 segments
        var completed = allSegments.Count > 1
            ? allSegments.Take(allSegments.Count - 1).ToList()
            : allSegments;

        int neededCount = Math.Max(1, (int)Math.Ceiling(config.LookbackSeconds / 2.0));
        var chosen = completed.Skip(Math.Max(0, completed.Count - neededCount)).ToList();

        Directory.CreateDirectory(config.OutputDirectory);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string outputPath = Path.Combine(config.OutputDirectory, $"clip_{stamp}.mp4");
        int suffix = 1;
        while (File.Exists(outputPath))
        {
            outputPath = Path.Combine(config.OutputDirectory, $"clip_{stamp}_{suffix++}.mp4");
        }
        string concatPath = Path.Combine(Path.GetTempPath(), $"clip67_concat_{Guid.NewGuid():N}.txt");

        try
        {
            var sb = new StringBuilder();
            foreach (var seg in chosen)
            {
                string escaped = seg.FullName.Replace('\\', '/').Replace("'", "'\\''");
                sb.AppendLine($"file '{escaped}'");
            }
            await File.WriteAllTextAsync(concatPath, sb.ToString());

            string bsf = _audioActive ? "-bsf:a aac_adtstoasc " : "";
            string args = $"-hide_banner -loglevel error -y -f concat -safe 0 -i \"{concatPath}\" -c copy {bsf}-movflags +faststart \"{outputPath}\"";

            var psi = new ProcessStartInfo(FfmpegPath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg remux.");
            string err = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            if (proc.ExitCode != 0 || !File.Exists(outputPath))
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Failed to assemble clip." : err.Trim());
            }
        }
        finally
        {
            try { File.Delete(concatPath); } catch { }
        }

        var fi = new FileInfo(outputPath);
        var (w, h, dur) = await ProbeClipAsync(outputPath);
        string localId = Guid.NewGuid().ToString("N");
        string? thumbPath = await GenerateThumbnailAsync(outputPath, localId);

        return new LocalClip
        {
            LocalId = localId,
            Title = $"Clip {DateTime.Now:MMM d HH:mm}",
            FilePath = outputPath,
            ThumbnailPath = thumbPath,
            SizeBytes = fi.Length,
            DurationSeconds = dur > 0 ? dur : chosen.Count * 2.0,
            Width = w,
            Height = h,
            CreatedAtUtc = DateTime.UtcNow,
        };
    }

    public async Task<string?> GenerateThumbnailAsync(string videoPath, string localId)
    {
        if (string.IsNullOrWhiteSpace(FfmpegPath) && !RefreshFfmpegPath())
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(FfmpegPath) || !File.Exists(videoPath))
        {
            return null;
        }

        string thumbsDir = Path.Combine(ConfigStore.AppDataDir, "thumbs");
        Directory.CreateDirectory(thumbsDir);
        string thumbPath = Path.Combine(thumbsDir, $"{localId}.jpg");

        foreach (string seek in new[] { "1", "0" })
        {
            try
            {
                string args = $"-hide_banner -loglevel error -y -ss {seek} -i \"{videoPath}\" -frames:v 1 -vf \"scale=480:-2\" -q:v 4 \"{thumbPath}\"";
                var psi = new ProcessStartInfo(FfmpegPath, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    await proc.WaitForExitAsync();
                    if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
                    {
                        return thumbPath;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public async Task<string?> GenerateFilmstripAsync(string videoPath, string localId, double durationSeconds, bool forceRegenerate = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(FfmpegPath) && !RefreshFfmpegPath())
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(FfmpegPath) || !File.Exists(videoPath))
        {
            return null;
        }

        string thumbsDir = Path.Combine(ConfigStore.AppDataDir, "thumbs");
        Directory.CreateDirectory(thumbsDir);
        string stripPath = Path.Combine(thumbsDir, $"{localId}_strip.jpg");
        if (!forceRegenerate && File.Exists(stripPath) && new FileInfo(stripPath).Length > 0)
        {
            return stripPath;
        }

        double safeDur = Math.Max(0.5, durationSeconds);
        string rate = (10.0 / safeDur).ToString("F4", CultureInfo.InvariantCulture);
        string args = $"-hide_banner -loglevel error -y -i \"{videoPath}\" -vf \"fps={rate},scale=160:90:force_original_aspect_ratio=increase,crop=160:90,tile=10x1\" -frames:v 1 -q:v 5 \"{stripPath}\"";

        try
        {
            var psi = new ProcessStartInfo(FfmpegPath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                await proc.WaitForExitAsync(ct);
                if (File.Exists(stripPath) && new FileInfo(stripPath).Length > 0)
                {
                    return stripPath;
                }
            }
        }
        catch { }

        return null;
    }

    public async Task TrimClipAsync(LocalClip clip, double startSeconds, double endSeconds)
    {
        if (string.IsNullOrWhiteSpace(FfmpegPath) && !RefreshFfmpegPath())
        {
            throw new FileNotFoundException("ffmpeg.exe was not found.");
        }
        if (string.IsNullOrWhiteSpace(FfmpegPath) || !File.Exists(clip.FilePath))
        {
            throw new FileNotFoundException("Clip file was not found.", clip.FilePath);
        }

        double start = Math.Max(0, startSeconds);
        double duration = endSeconds - start;
        if (duration < 0.2)
        {
            throw new InvalidOperationException("Trimmed clip must be at least 0.2 seconds long.");
        }

        string dir = Path.GetDirectoryName(clip.FilePath) ?? ConfigStore.AppDataDir;
        string tempOut = Path.Combine(dir, $".trim_{Guid.NewGuid():N}.mp4");

        try
        {
            string startStr = start.ToString("F3", CultureInfo.InvariantCulture);
            string durStr = duration.ToString("F3", CultureInfo.InvariantCulture);
            string args =
                $"-hide_banner -loglevel error -y " +
                $"-i \"{clip.FilePath}\" -ss {startStr} -t {durStr} " +
                $"-map 0:v:0 -map 0:a? " +
                $"-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p " +
                $"-c:a aac -b:a 160k -movflags +faststart \"{tempOut}\"";

            var psi = new ProcessStartInfo(FfmpegPath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg trim.");
            string err = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            if (proc.ExitCode != 0 || !File.Exists(tempOut) || new FileInfo(tempOut).Length == 0)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? "Failed to trim clip." : err.Trim());
            }

            File.Move(tempOut, clip.FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }

        var fi = new FileInfo(clip.FilePath);
        var (w, h, dur) = await ProbeClipAsync(clip.FilePath);
        clip.SizeBytes = fi.Length;
        clip.DurationSeconds = dur > 0 ? dur : duration;
        if (w > 0) clip.Width = w;
        if (h > 0) clip.Height = h;

        if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath))
        {
            try { File.Delete(clip.ThumbnailPath); } catch { }
        }
        string stripPath = Path.Combine(ConfigStore.AppDataDir, "thumbs", $"{clip.LocalId}_strip.jpg");
        if (File.Exists(stripPath))
        {
            try { File.Delete(stripPath); } catch { }
        }
        clip.ThumbnailPath = await GenerateThumbnailAsync(clip.FilePath, clip.LocalId);
        clip.RemoteClipId = null;
        clip.IsPublic = false;
        clip.ShareUrl = null;
    }

    public async Task<(int width, int height, double duration)> ProbeClipAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(FfprobePath))
        {
            RefreshFfmpegPath();
        }
        if (string.IsNullOrWhiteSpace(FfprobePath) || !File.Exists(FfprobePath))
        {
            return (0, 0, 0);
        }

        try
        {
            var psi = new ProcessStartInfo(
                FfprobePath,
                $"-v error -select_streams v:0 -show_entries stream=width,height -show_entries format=duration -of json \"{path}\""
            )
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (0, 0, 0);
            string json = await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();

            using var doc = JsonDocument.Parse(json);
            int w = 0, h = 0;
            double dur = 0;

            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
            {
                var s0 = streams[0];
                if (s0.TryGetProperty("width", out var wp)) w = wp.GetInt32();
                if (s0.TryGetProperty("height", out var hp)) h = hp.GetInt32();
            }
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var dp) &&
                double.TryParse(dp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDur))
            {
                dur = parsedDur;
            }
            return (w, h, dur);
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    private static string? FindBinary(string fileName)
    {
        string local = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(local)) return local;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetLink = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", fileName);
        if (File.Exists(wingetLink)) return wingetLink;

        string wingetPkgs = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetPkgs))
        {
            try
            {
                var found = Directory.GetFiles(wingetPkgs, fileName, SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
            catch { }
        }

        return null;
    }

    private static void CleanupBufferDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _cts?.Dispose();
    }
}
