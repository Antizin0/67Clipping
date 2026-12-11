using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AntizinClips.Models;

namespace AntizinClips.Services;

public sealed class ApiClient : IDisposable
{
    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    public async Task<UserProfile?> GetMeAsync(string baseUrl, string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/me");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null;

        var body = await res.Content.ReadAsStringAsync(ct);
        var parsed = JsonSerializer.Deserialize<MeResponse>(body);
        return parsed?.User;
    }

    public async Task<List<RemoteClipDto>> GetClipsAsync(string baseUrl, string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/clips");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Failed to load cloud clips ({(int)res.StatusCode}).");
        }

        var body = await res.Content.ReadAsStringAsync(ct);
        var parsed = JsonSerializer.Deserialize<ClipsListResponse>(body);
        return parsed?.Clips ?? new List<RemoteClipDto>();
    }

    public async Task<string> LoginWithBrowserAsync(string baseUrl, CancellationToken ct = default)
    {
        int port = FindFreePort();
        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string prefix = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var loginUrl = $"{baseUrl.TrimEnd('/')}/auth/app-login?port={port}&state={Uri.EscapeDataString(state)}";
        Process.Start(new ProcessStartInfo(loginUrl) { UseShellExecute = true });

        using var reg = ct.Register(() =>
        {
            try { listener.Stop(); } catch { }
        });

        while (true)
        {
            var ctx = await listener.GetContextAsync();
            var reqUrl = ctx.Request.Url;
            if (reqUrl == null || reqUrl.AbsolutePath != "/callback")
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            var query = System.Web.HttpUtility.ParseQueryString(reqUrl.Query);
            var incomingState = query["state"];
            var token = query["token"];

            if (!string.Equals(incomingState, state, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(token))
            {
                await WriteHtmlResponseAsync(ctx.Response, 400, "Sign-in failed (invalid state or missing token). You can close this tab.");
                throw new InvalidOperationException("Invalid login callback.");
            }

            await WriteHtmlResponseAsync(ctx.Response, 200, "Signed in to Antizin Clips! You can close this tab and return to the app.");
            return token;
        }
    }

    public async Task<RemoteClipDto> UploadClipAsync(
        string baseUrl,
        string token,
        LocalClip clip,
        bool makePublic,
        CancellationToken ct = default)
    {
        if (!File.Exists(clip.FilePath))
        {
            throw new FileNotFoundException("Local clip file was not found.", clip.FilePath);
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(clip.Title ?? "Clip"), "title");
        form.Add(new StringContent(makePublic ? "1" : "0"), "is_public");
        if (clip.Width > 0) form.Add(new StringContent(clip.Width.ToString()), "width");
        if (clip.Height > 0) form.Add(new StringContent(clip.Height.ToString()), "height");
        if (clip.DurationSeconds > 0) form.Add(new StringContent(clip.DurationSeconds.ToString("F1")), "duration_seconds");

        await using var fs = File.OpenRead(clip.FilePath);
        using var fileContent = new StreamContent(fs);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        form.Add(fileContent, "file", Path.GetFileName(clip.FilePath));

        FileStream? thumbStream = null;
        StreamContent? thumbContent = null;
        if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath))
        {
            thumbStream = File.OpenRead(clip.ThumbnailPath);
            thumbContent = new StreamContent(thumbStream);
            thumbContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(thumbContent, "thumbnail", "thumb.jpg");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/clips")
            {
                Content = form,
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            var parsed = JsonSerializer.Deserialize<UploadClipResponse>(body);

            if (!res.IsSuccessStatusCode || parsed?.Clip == null)
            {
                throw new InvalidOperationException(parsed?.Error ?? $"Upload failed ({(int)res.StatusCode}).");
            }

            return parsed.Clip;
        }
        finally
        {
            thumbContent?.Dispose();
            if (thumbStream != null) await thumbStream.DisposeAsync();
        }
    }

    public async Task<bool> DownloadThumbnailAsync(
        string baseUrl,
        string token,
        string remoteClipId,
        string destPath,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl.TrimEnd('/')}/api/clips/{Uri.EscapeDataString(remoteClipId)}/thumbnail"
        );
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return false;

        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        string tmp = destPath + ".tmp";
        await using (var fs = File.Create(tmp))
        {
            await res.Content.CopyToAsync(fs, ct);
        }
        File.Move(tmp, destPath, overwrite: true);
        return true;
    }

    public async Task DownloadClipVideoAsync(
        string baseUrl,
        string token,
        string remoteClipId,
        string destPath,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl.TrimEnd('/')}/api/clips/{Uri.EscapeDataString(remoteClipId)}/video"
        );
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Download failed ({(int)res.StatusCode}).");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        string tmp = destPath + ".tmp";
        try
        {
            await using (var fs = File.Create(tmp))
            {
                await res.Content.CopyToAsync(fs, ct);
            }
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public async Task<ShareClipResponse> ShareClipAsync(
        string baseUrl,
        string token,
        string remoteClipId,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Post,
            $"{baseUrl.TrimEnd('/')}/api/clips/{Uri.EscapeDataString(remoteClipId)}/share"
        );
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Share failed ({(int)res.StatusCode}): {body}");
        }

        return JsonSerializer.Deserialize<ShareClipResponse>(body)
            ?? throw new InvalidOperationException("Unexpected share response.");
    }

    public async Task DeleteRemoteClipAsync(
        string baseUrl,
        string token,
        string remoteClipId,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(
            HttpMethod.Delete,
            $"{baseUrl.TrimEnd('/')}/api/clips/{Uri.EscapeDataString(remoteClipId)}"
        );
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException($"Cloud delete failed ({(int)res.StatusCode}).");
        }
    }

    private static int FindFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task WriteHtmlResponseAsync(HttpListenerResponse resp, int statusCode, string message)
    {
        var html = $"<!doctype html><html><body style='background:#0f0f10;color:#eee;font-family:system-ui;display:grid;place-items:center;min-height:100vh;margin:0'><div>{WebUtility.HtmlEncode(message)}</div></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        resp.StatusCode = statusCode;
        resp.ContentType = "text/html; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
