using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace LinkFlow;

/// <summary>Things the web server needs from the Windows desktop side.</summary>
internal interface IHostBridge
{
    Task<bool> SetClipboardText(string text);
    Task<string> GetClipboardText();
    Task<(string[] Names, bool HasImage)> GetClipboardFileInfo();
    Task<bool> SetClipboardFile(string path);
    void RevealInExplorer(string path);
    void OpenFile(string path);
    bool Wake();
    void RequestShutdown();
}

/// <summary>
/// LAN web server: static UI, REST API, WebSocket timeline, pairing-token auth and file storage.
/// </summary>
internal sealed class LinkFlowServer
{
    private const string Category = "LinkFlow.Server";
    private const string AttachmentSharePrefix = "/share/";
    private static readonly TimeSpan AttachmentShareLifetime = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly FileExtensionContentTypeProvider MimeTypes = new();
    private static readonly HashSet<string> ApiPaths = new(StringComparer.Ordinal)
    {
        "/api/messages", "/api/months", "/api/upload", "/api/attachment-share", "/api/system/info", "/api/system/clipboard",
        "/api/system/open-file", "/api/system/copy-file", "/api/system/wake", "/api/system/shutdown",
    };

    private readonly AppPaths _paths;
    private readonly IHostBridge _host;
    private readonly object _dataLock = new();
    private readonly object _networkLock = new();
    private readonly object _peerLock = new();
    private readonly object _transferLock = new();
    private readonly ConcurrentDictionary<WsClient, byte> _clients = new();

    private MessageDb _db = null!;
    private ITimeLimitedDataProtector _attachmentShareProtector = null!;
    private WebApplication? _app;
    private string _token = "";
    private sealed record LanAddresses(List<string> All, HashSet<string> Local)
    {
        public string Preferred => All[0];
    }
    private volatile LanAddresses _addresses = new(["127.0.0.1"], ["127.0.0.1", "::1"]);
    private int _activeFileTransfers;
    private bool _shutdownRequested;
    private volatile bool _autoClipboard = true;
    private HostDiscovery? _discovery;

    public LinkFlowServer(AppPaths paths, IHostBridge host)
    {
        _paths = paths;
        _host = host;
    }

    public int Port { get; private set; }
    public string PcUrl => $"http://localhost:{Port}";
    public string PhoneUrl => $"http://{_addresses.Preferred}:{Port}/?token={Uri.EscapeDataString(_token)}";

    private string UploadTempDir => Path.Combine(_paths.DataDir, ".uploads");

    // ------------------------------------------------------------------ lifecycle

    public async Task StartAsync(bool loopbackOnly = false)
    {
        Directory.CreateDirectory(_paths.FilesDir);
        Directory.CreateDirectory(_paths.ThumbsDir);
        _db = new MessageDb(_paths.DbPath);
        _token = LoadOrCreateToken();
        RefreshLanAddresses(null, EventArgs.Empty);

        int port = NetworkHelper.FindFreePort(AppInfo.DefaultPort);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _paths.Root,
            Args = Array.Empty<string>(),
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new FileLoggerProvider());
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("System", LogLevel.Warning);
        builder.Services.AddDataProtection().SetApplicationName("LinkFlow")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(_paths.DataDir, ".attachment-keys")))
            .ProtectKeysWithDpapi();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = AppInfo.MaxRequestBytes;
            options.Listen(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
        });

        var app = builder.Build();
        _attachmentShareProtector = app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("LinkFlow.AttachmentShare.v1").ToTimeLimitedDataProtector();
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            if (!await TryHandleAsync(context)) await next(context);
        });

        var staticFiles = new PhysicalFileProvider(_paths.StaticDir);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = staticFiles });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = staticFiles,
            ServeUnknownFileTypes = true,
            OnPrepareResponse = c =>
            {
                var headers = c.Context.Response.Headers;
                headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                headers["Pragma"] = "no-cache";
                headers["Expires"] = "0";
            },
        });

        await app.StartAsync();
        _app = app;
        Port = port;
        if (loopbackOnly) return;
        NetworkChange.NetworkAddressChanged += RefreshLanAddresses;
        RefreshLanAddresses(null, EventArgs.Empty);
        try {
            _discovery = new HostDiscovery(_token, port, _addresses.All);
            _discovery.Start();
        } catch (SocketException error) {
            AppLog.Warn(Category, "Startup notifications unavailable; manual connection remains usable", error);
        }
    }

    public async Task StopAsync()
    {
        NetworkChange.NetworkAddressChanged -= RefreshLanAddresses;
        _discovery?.Dispose();
        _discovery = null;
        foreach (var client in _clients.Keys)
        {
            try { client.Socket.Abort(); } catch { }
        }
        if (_app == null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _app.StopAsync(cts.Token);
        }
        catch
        {
            // Ignore.
        }
        await _app.DisposeAsync();
        _app = null;
    }

    private void RefreshLanAddresses(object? sender, EventArgs args)
    {
        lock (_networkLock)
        {
            var ips = NetworkHelper.GetLanIps();
            if (_addresses.All.SequenceEqual(ips)) return;
            _addresses = new LanAddresses(ips, new HashSet<string>(ips) { "127.0.0.1", "::1" });
            BroadcastToHosts(new { type = "network_changed", lan_ip = ips[0], all_ips = ips, port = Port });
        }
    }

    private string LoadOrCreateToken()
    {
        lock (JsonFile.Lock)
        {
            var config = JsonFile.Read(_paths.ConfigPath);
            if (config["pairing_token"] is JsonValue value && value.TryGetValue(out string? existing) &&
                existing != null && existing.Length >= 32)
                return existing;

            string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            config["pairing_token"] = token;
            JsonFile.Write(_paths.ConfigPath, config);
            return token;
        }
    }

    // ------------------------------------------------------------------ request plumbing

    private sealed class HttpError : Exception
    {
        public HttpError(int status, string message) : base(message) => Status = status;
        public int Status { get; }
    }

    private static string RemoteIp(HttpContext ctx)
    {
        var address = ctx.Connection.RemoteIpAddress;
        if (address == null) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.ToString();
    }

    private bool IsHost(HttpContext ctx) => _addresses.Local.Contains(RemoteIp(ctx));

    private static bool OriginAllowed(HttpContext ctx)
    {
        string origin = ctx.Request.Headers["Origin"].ToString();
        if (string.IsNullOrEmpty(origin)) return true;
        int sep = origin.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0) return false;
        string scheme = origin.Substring(0, sep).ToLowerInvariant();
        string netloc = origin.Substring(sep + 3).TrimEnd('/');
        return (scheme == "http" || scheme == "https") &&
               string.Equals(netloc, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private bool Authorized(HttpContext ctx)
    {
        if (IsHost(ctx)) return true;
        string supplied = ctx.Request.Headers["X-LinkFlow-Token"].ToString();
        if (supplied.Length == 0) supplied = ctx.Request.Query["token"].ToString();
        return supplied.Length > 0 &&
               CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(_token));
    }

    private async Task<bool> GuardAsync(HttpContext ctx)
    {
        if (!OriginAllowed(ctx))
        {
            await WriteJson(ctx, new { error = "Cross-origin request rejected" }, 403);
            return false;
        }
        if (!Authorized(ctx))
        {
            await WriteJson(ctx, new { error = "Pairing token required" }, 401);
            return false;
        }
        return true;
    }

    private void RequireHost(HttpContext ctx)
    {
        if (!IsHost(ctx)) throw new HttpError(403, "This operation is only available on the host PC");
    }

    private static HttpError MethodNotAllowed() => new(405, "Method Not Allowed");

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonOpts);

    private static async Task WriteJson(HttpContext ctx, object body, int status = 200)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=UTF-8";
        await ctx.Response.WriteAsync(Json(body));
    }

    private static string? Arg(HttpContext ctx, string name)
    {
        var values = ctx.Request.Query[name];
        return values.Count == 0 ? null : values[values.Count - 1];
    }

    private static async Task<JsonElement> ReadJsonBody(HttpContext ctx)
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        return doc.RootElement.Clone();
    }

    private static string? GetString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>Device names come from the client; keep them short and free of control characters.</summary>
    private static string CleanDeviceName(string? raw)
    {
        var sb = new StringBuilder();
        foreach (char c in raw ?? "") if (!char.IsControl(c)) sb.Append(c);
        string name = sb.ToString().Trim();
        return name.Length > 32 ? name.Substring(0, 32) : name;
    }

    /// <summary>This PC has no battery: treat it as a desktop, otherwise a laptop.</summary>
    private static readonly string HostKind =
        System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus
            .HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) ? "desktop" : "laptop";

    /// <summary>"computer", "desktop" or "mobile" (phone/tablet); anything else is unknown.</summary>
    private static string CleanDeviceKind(string? raw) => raw?.Trim() is "computer" or "desktop" or "mobile" ? raw.Trim() : "";

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string GuessMime(string fileName) =>
        Path.GetExtension(fileName).Equals(".apk", StringComparison.OrdinalIgnoreCase)
            ? "application/vnd.android.package-archive"
            : MimeTypes.TryGetContentType(fileName, out var type) ? type : "application/octet-stream";

    // How uploaded files are served / opened. Keep PreviewExts in sync with static/js/app.js.
    // Images, PDF, video and audio render in the browser as-is.
    private static readonly HashSet<string> MediaPreviewExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".ico", ".avif",
        ".pdf", ".mp4", ".webm", ".mov", ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a",
    };

    // Text-like files are served as plain text (UTF-8). HTML/SVG/XML are included on purpose:
    // rendering them would run uploaded scripts on the app's own origin.
    private static readonly HashSet<string> TextPreviewExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".json", ".log", ".ini", ".cfg", ".conf", ".toml",
        ".yml", ".yaml", ".xml", ".html", ".htm", ".svg", ".css", ".js", ".ts", ".py", ".java", ".c",
        ".cpp", ".h", ".cs", ".go", ".rs", ".sql", ".tex", ".bib", ".r",
    };

    // Opened with the system default program on the PC. Anything else (scripts, executables,
    // unknown types) is only revealed in Explorer, never launched.
    private static readonly HashSet<string> SystemOpenExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".dot", ".dotx", ".rtf", ".odt", ".xls", ".xlsx", ".xlsm", ".ods",
        ".ppt", ".pptx", ".odp", ".key", ".pages", ".numbers", ".epub",
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz",
        ".heic", ".tif", ".tiff", ".mkv", ".avi", ".flv", ".wmv", ".wma",
    };

    private static string? ManagedPath(string baseDir, string? relative)
    {
        if (string.IsNullOrEmpty(relative)) return null;
        try
        {
            string basePath = Path.GetFullPath(baseDir);
            string candidate = Path.GetFullPath(Path.Combine(basePath, relative));
            string prefix = basePath.EndsWith(Path.DirectorySeparatorChar) ? basePath : basePath + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> TryHandleAsync(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? "/";

        if (path == "/ws")
        {
            if (await GuardAsync(ctx)) await HandleWebSocket(ctx);
            return true;
        }
        if (path.StartsWith(AttachmentSharePrefix, StringComparison.Ordinal))
        {
            await ServeAttachmentShare(ctx, path[AttachmentSharePrefix.Length..]);
            return true;
        }
        if (path.StartsWith("/files/", StringComparison.Ordinal))
        {
            if (await GuardAsync(ctx))
                await RunFileTransfer(ctx, () => ServeManagedFile(ctx, _paths.FilesDir, path["/files/".Length..]));
            return true;
        }
        if (path.StartsWith("/thumbs/", StringComparison.Ordinal))
        {
            if (await GuardAsync(ctx))
                await RunFileTransfer(ctx, () => ServeManagedFile(ctx, _paths.ThumbsDir, path["/thumbs/".Length..]));
            return true;
        }
        if (!ApiPaths.Contains(path)) return false;

        if (!await GuardAsync(ctx)) return true;
        if (HttpMethods.IsOptions(ctx.Request.Method))
        {
            ctx.Response.StatusCode = 204;
            return true;
        }

        try
        {
            switch (path)
            {
                case "/api/messages": await HandleMessages(ctx); break;
                case "/api/months": await HandleMonths(ctx); break;
                case "/api/upload": await RunFileTransfer(ctx, () => HandleUpload(ctx)); break;
                case "/api/attachment-share": await CreateAttachmentShare(ctx); break;
                case "/api/system/info": await HandleSystemInfo(ctx); break;
                case "/api/system/clipboard": await HandleClipboard(ctx); break;
                case "/api/system/open-file": await HandleOpenFile(ctx); break;
                case "/api/system/copy-file": await HandleCopyFile(ctx); break;
                case "/api/system/wake": await HandleWake(ctx); break;
                case "/api/system/shutdown": await HandleShutdown(ctx); break;
            }
        }
        catch (HttpError e)
        {
            if (!ctx.Response.HasStarted) await WriteJson(ctx, new { error = e.Message }, e.Status);
        }
        catch (Exception ex)
        {
            AppLog.Error(Category, $"{ctx.Request.Method} {path} failed", ex);
            if (!ctx.Response.HasStarted) await WriteJson(ctx, new { error = ex.Message }, 500);
        }
        return true;
    }

    // ------------------------------------------------------------------ handlers

    private async Task HandleMessages(HttpContext ctx)
    {
        string method = ctx.Request.Method;
        if (HttpMethods.IsGet(method))
        {
            if (Arg(ctx, "receive_cursor") == "1") {
                await WriteJson(ctx, new { status = "ok", cursor = NowMs() });
                return;
            }
            if (long.TryParse(Arg(ctx, "receive_after"), out long after)) {
                var files = _db.GetFilesAfter(Math.Max(0, after), Arg(ctx, "after_id") ?? "", 200);
                await WriteJson(ctx, new { status = "ok", messages = files });
                return;
            }
            int limit = int.TryParse(Arg(ctx, "limit"), out int l) ? Math.Clamp(l, 1, 500) : 50;
            long? beforeTs = long.TryParse(Arg(ctx, "before_ts"), out long b) ? b : null;
            string? search = Arg(ctx, "search");
            string? month = Arg(ctx, "month");
            if (!string.IsNullOrEmpty(month) && !DateTime.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                await WriteJson(ctx, new { error = "Invalid month" }, 400);
                return;
            }
            var messages = _db.GetMessages(limit, beforeTs,
                string.IsNullOrEmpty(search) ? null : search,
                string.IsNullOrEmpty(month) ? null : month, Arg(ctx, "before_id"));
            await WriteJson(ctx, new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["messages"] = messages,
                ["month"] = month,
            });
            return;
        }

        if (!HttpMethods.IsDelete(method)) throw MethodNotAllowed();

        string? id = Arg(ctx, "id");
        bool clearAll = string.IsNullOrEmpty(id);
        if (clearAll) RequireHost(ctx);
        var (count, warning) = DeleteRecords(clearAll ? null : id);
        if (clearAll) await WriteJson(ctx, new { status = "ok", cleared_count = count, warning });
        else await WriteJson(ctx, new { status = "ok", deleted = id, warning });
    }

    private async Task HandleMonths(HttpContext ctx)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method)) throw MethodNotAllowed();
        await WriteJson(ctx, new { status = "ok", months = _db.GetRecordedMonths() });
    }

    private async Task CreateAttachmentShare(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();
        ctx.Response.Headers.CacheControl = "no-store";
        JsonElement body;
        try { body = await ReadJsonBody(ctx); }
        catch (JsonException) { throw new HttpError(400, "无效的附件分享请求"); }

        string? id = GetString(body, "id");
        string variant = GetString(body, "variant") ?? "original";
        if (string.IsNullOrEmpty(id) || variant is not ("original" or "compressed"))
            throw new HttpError(400, "请选择要分享的附件");
        if (FindShareAttachment(id, variant == "compressed") == null)
            throw new HttpError(404, "附件不存在或已被删除");

        string ticket = _attachmentShareProtector.Protect($"{variant}:{id}", AttachmentShareLifetime);
        await WriteJson(ctx, new { status = "ok", share_path = AttachmentSharePrefix + ticket });
    }

    private async Task ServeAttachmentShare(HttpContext ctx, string ticket)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            await WriteJson(ctx, new { error = "Method Not Allowed" }, 405);
            return;
        }

        string? attachment = null;
        if (ticket.Length is > 0 and <= 2048)
        {
            try
            {
                string payload = _attachmentShareProtector.Unprotect(ticket);
                int separator = payload.IndexOf(':');
                if (separator > 0 && payload[..separator] is "original" or "compressed")
                    attachment = FindShareAttachment(payload[(separator + 1)..], payload[..separator] == "compressed");
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                // An invalid or expired ticket carries no attachment permissions.
            }
        }

        if (attachment == null)
        {
            await WriteJson(ctx, new { error = "附件分享链接已失效，或文件已被删除" }, 404);
            return;
        }
        await RunFileTransfer(ctx, () => TypedResults.PhysicalFile(attachment, GuessMime(attachment),
            fileDownloadName: Path.GetFileName(attachment), enableRangeProcessing: true).ExecuteAsync(ctx));
    }

    private string? FindShareAttachment(string id, bool compressed)
    {
        var message = _db.GetById(id);
        if (message == null || !Equals(message["msg_type"], "file")) return null;
        string? path = ManagedPath(compressed ? _paths.ThumbsDir : _paths.FilesDir,
            message.GetValueOrDefault(compressed ? "thumb_path" : "file_path") as string);
        return path != null && File.Exists(path) ? path : null;
    }

    private async Task HandleUpload(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();

        string requestId = ctx.Request.Headers["X-LinkFlow-Upload-Id"].ToString();
        Guid uploadId = Guid.NewGuid();
        if (requestId.Length != 0 && !Guid.TryParseExact(requestId, "N", out uploadId))
            throw new HttpError(400, "无效的文件发送编号，请重新选择文件。");
        string sender = IsHost(ctx) ? "pc" : "phone";
        string note = Arg(ctx, "note") ?? "";
        string device = CleanDeviceName(Arg(ctx, "device"));
        string kind = CleanDeviceKind(Arg(ctx, "kind"));

        string? boundary = null;
        if (MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType) &&
            mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary))
        {
            await WriteJson(ctx, new { error = "No file uploaded" }, 400);
            return;
        }

        Directory.CreateDirectory(UploadTempDir);
        string? tempPath = null;
        string? rawName = null;
        long size = 0;
        bool tooLarge = false;
        string transferId = "transfer-" + Guid.NewGuid().ToString("N");
        long expected = long.TryParse(ctx.Request.Headers["X-LinkFlow-File-Size"], out long declared) && declared >= 0 ? declared : 0;
        long lastProgress = 0;
        void ReportTransfer(string state, string detail = "") => Broadcast(new {
            type = "file_receiving", status = state, detail,
            percent = expected > 0 ? (int)Math.Min(99, size * 100.0 / expected) : -1,
            message = new { id = transferId, timestamp = NowMs(), sender, msg_type = "file", file_name = SafeFileName(rawName), file_path = "", file_size = expected, device_name = device, device_kind = kind, receiving = true }
        });

        try
        {
            var reader = new MultipartReader(boundary, ctx.Request.Body);
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(ctx.RequestAborted)) != null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                {
                    await section.Body.CopyToAsync(Stream.Null, ctx.RequestAborted);
                    continue;
                }

                string name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                bool isFile = disposition.FileName.HasValue || disposition.FileNameStar.HasValue;

                if (isFile && name == "file" && tempPath == null)
                {
                    rawName = disposition.FileNameStar.HasValue
                        ? disposition.FileNameStar.Value
                        : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                    tempPath = Path.Combine(UploadTempDir, Guid.NewGuid().ToString("N") + ".part");
                    ReportTransfer("running");

                    await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        var buffer = new byte[81920];
                        int read;
                        while ((read = await section.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                        {
                            size += read;
                            if (size > AppInfo.MaxUploadBytes)
                            {
                                tooLarge = true;
                                break;
                            }
                            await output.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                            if (NowMs() - lastProgress >= 250) { lastProgress = NowMs(); ReportTransfer("running"); }
                        }
                    }
                    if (tooLarge) break;
                }
                else if (!isFile && name == "device")
                {
                    using var deviceReader = new StreamReader(section.Body, Encoding.UTF8);
                    device = CleanDeviceName(await deviceReader.ReadToEndAsync(ctx.RequestAborted));
                }
                else if (!isFile && name == "kind")
                {
                    using var kindReader = new StreamReader(section.Body, Encoding.UTF8);
                    kind = CleanDeviceKind(await kindReader.ReadToEndAsync(ctx.RequestAborted));
                }
                else if (!isFile && name == "note")
                {
                    using var noteReader = new StreamReader(section.Body, Encoding.UTF8);
                    note = await noteReader.ReadToEndAsync(ctx.RequestAborted);
                }
                else
                {
                    await section.Body.CopyToAsync(Stream.Null, ctx.RequestAborted);
                }
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            tooLarge = true;
        }
        catch
        {
            DeleteQuietly(tempPath);
            if (rawName != null) ReportTransfer("failed", "传输中断，请发送端重试");
            throw;
        }

        if (tooLarge)
        {
            DeleteQuietly(tempPath);
            ReportTransfer("failed", "文件超过接收大小上限");
            await WriteJson(ctx, new { error = $"File exceeds the {AppInfo.MaxUploadBytes / (1024 * 1024)} MB upload limit" }, 413);
            return;
        }
        if (tempPath == null)
        {
            await WriteJson(ctx, new { error = "No file uploaded" }, 400);
            return;
        }

        string fileName = SafeFileName(rawName);
        string recordId = uploadId.ToString();
        Dictionary<string, object?> record;
        bool replayed = false;
        string? movedPath = null;
        string? movedThumb = null;
        // Phone photos can be several MB; also keep a small JPEG that is handy to paste elsewhere.
        string? thumbTemp = await Task.Run(() => ImageCompressor.TryCompress(tempPath, fileName, UploadTempDir));
        lock (_dataLock)
        {
            try
            {
                var previous = requestId.Length == 0 ? null : _db.GetById(recordId);
                if (previous != null)
                {
                    if (!Equals(previous["msg_type"], "file") || !Equals(previous["sender"], sender) ||
                        !Equals(previous["file_name"], fileName) || !Equals(previous["file_size"], size))
                        throw new HttpError(409, "文件发送编号与已保存的附件不一致。");
                    DeleteQuietly(tempPath);
                    DeleteQuietly(thumbTemp);
                    record = previous;
                    replayed = true;
                }
                else
                {
                    // Each file has its own storage path, including files with the same name.
                    string month = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                    string relativeDir = $"{month}/{recordId}";
                    string targetDir = Path.Combine(_paths.FilesDir, month, recordId);
                    Directory.CreateDirectory(targetDir);

                    string targetPath = Path.Combine(targetDir, fileName);
                    File.Move(tempPath, targetPath);
                    movedPath = targetPath; // Only this request's successful move may be rolled back.
                    record = NewRecord(sender, "file", note.Trim(), fileName, $"{relativeDir}/{fileName}",
                        size, GuessMime(fileName), device, kind, recordId);

                    if (thumbTemp != null)
                    {
                        string thumbDir = Path.Combine(_paths.ThumbsDir, month, recordId);
                        Directory.CreateDirectory(thumbDir);
                        var (stem, _) = SplitExt(fileName);
                        string thumbName = $"{stem}_compressed.jpg";
                        string thumbPath = Path.Combine(thumbDir, thumbName);
                        File.Move(thumbTemp, thumbPath);
                        movedThumb = thumbPath;
                        record["thumb_path"] = $"{relativeDir}/{thumbName}";
                        record["thumb_size"] = new FileInfo(thumbPath).Length;
                    }
                    _db.Insert(record);
                }
            }
            catch
            {
                DeleteQuietly(movedPath);
                DeleteQuietly(movedThumb);
                DeleteQuietly(thumbTemp);
                DeleteQuietly(tempPath);
                ReportTransfer("failed", "保存失败，请发送端重试");
                throw;
            }
            if (replayed) Broadcast(new { type = "file_receive_finished", transfer_id = transferId });
            else Broadcast(new { type = "new_message", message = record, transfer_id = transferId });
        }

        await WriteJson(ctx, new { status = "ok", message = record });
    }

    private async Task HandleSystemInfo(HttpContext ctx)
    {
        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            bool isHost = IsHost(ctx);
            var addresses = _addresses;
            var response = new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["version"] = AppInfo.Version,
                ["lan_ip"] = addresses.Preferred,
                ["all_ips"] = addresses.All,
                ["host_name"] = Environment.MachineName,
                ["host_kind"] = HostKind,
                ["port"] = Port,
                ["auto_clipboard"] = _autoClipboard,
                ["is_host"] = isHost,
                ["max_upload_bytes"] = AppInfo.MaxUploadBytes,
                ["upload_receipts"] = true,
                ["stats"] = _db.GetStats(),
            };
            if (isHost)
            {
                response["pairing_token"] = _token;
                response["online_devices"] = CountPeers();
                response["active_file_transfers"] = Volatile.Read(ref _activeFileTransfers);
                // Shown in the pairing dialog: "make sure the device is on <this> Wi-Fi". Not sent to other devices.
                response["wifi_name"] = NetworkHelper.GetWifiName(addresses.Preferred);
            }
            await WriteJson(ctx, response);
            return;
        }

        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();
        RequireHost(ctx);
        JsonElement body;
        try
        {
            body = await ReadJsonBody(ctx);
        }
        catch (Exception ex)
        {
            await WriteJson(ctx, new { error = ex.Message }, 400);
            return;
        }
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("auto_clipboard", out var value))
            _autoClipboard = Truthy(value);
        await WriteJson(ctx, new { status = "ok", auto_clipboard = _autoClipboard });
    }

    private async Task HandleClipboard(HttpContext ctx)
    {
        RequireHost(ctx);
        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            if (ctx.Request.Query["format"] == "files")
            {
                var info = await _host.GetClipboardFileInfo();
                await WriteJson(ctx, new { names = info.Names, hasImage = info.HasImage });
                return;
            }
            string text = await _host.GetClipboardText();
            await WriteJson(ctx, new { status = "ok", text });
            return;
        }
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();
        JsonElement body;
        try
        {
            body = await ReadJsonBody(ctx);
        }
        catch (Exception ex)
        {
            await WriteJson(ctx, new { error = ex.Message }, 400);
            return;
        }
        bool ok = await _host.SetClipboardText(GetString(body, "text") ?? "");
        await WriteJson(ctx, new { status = ok ? "ok" : "failed" });
    }

    private async Task HandleOpenFile(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();
        RequireHost(ctx);
        var body = await ReadJsonBody(ctx);
        string? id = GetString(body, "id");
        var message = id == null ? null : _db.GetById(id);
        string? filePath = message?.GetValueOrDefault("file_path") as string;
        if (string.IsNullOrEmpty(filePath))
        {
            await WriteJson(ctx, new { error = "File not found" }, 404);
            return;
        }

        string? fullPath = ManagedPath(_paths.FilesDir, filePath);
        if (fullPath != null && (File.Exists(fullPath) || Directory.Exists(fullPath)))
        {
            // mode "open": launch with the default program, but only for known-safe types.
            bool open = GetString(body, "mode") == "open" && File.Exists(fullPath)
                && SystemOpenExts.Contains(Path.GetExtension(fullPath));
            if (open) _host.OpenFile(fullPath);
            else _host.RevealInExplorer(fullPath);
            await WriteJson(ctx, new { status = "ok", action = open ? "opened" : "revealed", path = fullPath });
        }
        else
        {
            await WriteJson(ctx, new { error = "File does not exist on disk" }, 404);
        }
    }

    private async Task HandleCopyFile(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();
        RequireHost(ctx);
        try
        {
            var body = await ReadJsonBody(ctx);
            string? id = GetString(body, "id");
            var message = id == null ? null : _db.GetById(id);
            bool compressed = GetString(body, "variant") == "compressed";
            string? filePath = message?.GetValueOrDefault(compressed ? "thumb_path" : "file_path") as string;
            if (message == null || string.IsNullOrEmpty(filePath))
            {
                await WriteJson(ctx, new { error = "未找到对应的文件记录" }, 404);
                return;
            }

            string? fullPath = ManagedPath(compressed ? _paths.ThumbsDir : _paths.FilesDir, filePath);
            if (fullPath == null || !File.Exists(fullPath))
            {
                await WriteJson(ctx, new { error = "本地磁盘上未找到该物理文件" }, 404);
                return;
            }

            if (await _host.SetClipboardFile(fullPath))
                await WriteJson(ctx, new { status = "ok", path = fullPath, file_name = Path.GetFileName(fullPath) });
            else
                await WriteJson(ctx, new { error = "Windows 剪贴板被其他应用占用，复制失败，请稍后重试" }, 500);
        }
        catch (Exception ex)
        {
            await WriteJson(ctx, new { error = "复制异常: " + ex.Message }, 500);
        }
    }

    private async Task HandleWake(HttpContext ctx)
    {
        string method = ctx.Request.Method;
        if (!HttpMethods.IsPost(method) && !HttpMethods.IsGet(method)) throw MethodNotAllowed();
        RequireHost(ctx);

        bool windowActivated = false;
        try
        {
            windowActivated = _host.Wake();
        }
        catch (Exception ex)
        {
            AppLog.Warn(Category, "Wake callback error", ex);
        }

        var localClients = _clients.Keys.Where(c => c.Ip == "127.0.0.1" || c.Ip == "::1").ToList();
        string payload = Json(new { type = "wake_tab" });
        foreach (var client in localClients) client.Send(payload);

        await WriteJson(ctx, new
        {
            status = "ok",
            window_activated = windowActivated,
            has_client = localClients.Count > 0,
            client_count = localClients.Count,
        });
    }

    private async Task HandleShutdown(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw MethodNotAllowed();
        RequireHost(ctx);
        lock (_transferLock)
        {
            if (_activeFileTransfers != 0)
                throw new HttpError(409, "文件仍在传输，请等传输完成后再退出。");
            _shutdownRequested = true;
        }
        try
        {
            await WriteJson(ctx, new { status = "ok", message = "LinkFlow is shutting down" });
            await ctx.Response.CompleteAsync();
        }
        finally
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                _host.RequestShutdown();
            });
        }
    }

    private async Task RunFileTransfer(HttpContext ctx, Func<Task> transfer)
    {
        bool accepted;
        lock (_transferLock)
        {
            accepted = !_shutdownRequested;
            if (accepted) _activeFileTransfers++;
        }
        if (!accepted)
        {
            await WriteJson(ctx, new { error = "LinkFlow 正在退出，请稍后重试。" }, 503);
            return;
        }
        try { await transfer(); }
        finally
        {
            lock (_transferLock) _activeFileTransfers--;
        }
    }

    private async Task ServeManagedFile(HttpContext ctx, string baseDir, string relative)
    {
        string method = ctx.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            await WriteJson(ctx, new { error = "Method Not Allowed" }, 405);
            return;
        }
        string? fullPath = ManagedPath(baseDir, relative);
        if (fullPath == null)
        {
            await WriteJson(ctx, new { error = "Forbidden" }, 403);
            return;
        }
        if (!File.Exists(fullPath))
        {
            await WriteJson(ctx, new { error = "Not Found" }, 404);
            return;
        }
        string ext = Path.GetExtension(fullPath);
        if (MediaPreviewExts.Contains(ext))
        {
            await TypedResults.PhysicalFile(fullPath, GuessMime(fullPath), enableRangeProcessing: true).ExecuteAsync(ctx);
        }
        else if (TextPreviewExts.Contains(ext))
        {
            await TypedResults.PhysicalFile(fullPath, "text/plain; charset=utf-8", enableRangeProcessing: true).ExecuteAsync(ctx);
        }
        else
        {
            // Everything else downloads instead of being rendered or run by the browser.
            await TypedResults.PhysicalFile(fullPath, GuessMime(fullPath),
                fileDownloadName: Path.GetFileName(fullPath), enableRangeProcessing: true).ExecuteAsync(ctx);
        }
    }

    // ------------------------------------------------------------------ WebSocket

    private sealed class WsClient
    {
        private readonly Channel<string> _outgoing =
            Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

        public WsClient(WebSocket socket, string ip, bool isHost)
        {
            Socket = socket;
            Ip = ip;
            IsHost = isHost;
        }

        public WebSocket Socket { get; }
        public string Ip { get; }
        public bool IsHost { get; }

        public void Send(string payload) => _outgoing.Writer.TryWrite(payload);
        public void Complete() => _outgoing.Writer.TryComplete();

        public async Task RunSenderAsync(CancellationToken token)
        {
            try
            {
                await foreach (string payload in _outgoing.Reader.ReadAllAsync(token))
                {
                    if (Socket.State != WebSocketState.Open) break;
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
                }
            }
            catch
            {
                // Connection closed.
            }
        }
    }

    private void Broadcast(object data)
    {
        string payload = Json(data);
        foreach (var client in _clients.Keys) client.Send(payload);
    }

    private int CountPeers() => _clients.Keys.Where(c => !c.IsHost).Select(c => c.Ip).Distinct().Count();

    private void BroadcastToHosts(object data)
    {
        string payload = Json(data);
        foreach (var client in _clients.Keys.Where(c => c.IsHost)) client.Send(payload);
    }

    private async Task HandleWebSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            await WriteJson(ctx, new { error = "Can \"Upgrade\" only to \"WebSocket\"." }, 400);
            return;
        }

        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        var client = new WsClient(socket, RemoteIp(ctx), IsHost(ctx));
        lock (_peerLock)
        {
            _clients[client] = 0;
            client.Send(Json(new
            {
                type = "connected",
                lan_ip = _addresses.Preferred,
                port = Port,
                auto_clipboard = _autoClipboard,
                is_host = client.IsHost,
                online_devices = client.IsHost ? CountPeers() : (int?)null,
                text_receipts = true,
                upload_receipts = true,
            }));
            if (!client.IsHost)
                BroadcastToHosts(new { type = "peer_connected", online_devices = CountPeers() });
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var senderTask = client.RunSenderAsync(cts.Token);
        try
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 10 * 1024 * 1024) break;
                if (!result.EndOfMessage) continue;
                if (result.MessageType == WebSocketMessageType.Text)
                    OnWebSocketMessage(client, Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch
        {
            // Client disconnected.
        }
        finally
        {
            lock (_peerLock)
            {
                _clients.TryRemove(client, out _);
                if (!client.IsHost)
                    BroadcastToHosts(new { type = "peers_changed", online_devices = CountPeers() });
            }
            client.Complete();
            cts.Cancel();
            try { await senderTask; } catch { }
            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
            {
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
            }
        }
    }

    private void OnWebSocketMessage(WsClient client, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            switch (GetString(root, "type"))
            {
                case "text":
                    ReceiveText(client, root);
                    break;
                case "delete":
                {
                    string? id = GetString(root, "id");
                    if (string.IsNullOrEmpty(id)) return;
                    DeleteRecords(id);
                    break;
                }
                case "clear_all":
                    if (!client.IsHost)
                    {
                        client.Send(Json(new { type = "error", error = "Clearing all data is only available on the host PC" }));
                        return;
                    }
                    DeleteRecords(null);
                    break;
                case "ping":
                    client.Send(Json(new { type = "pong" }));
                    break;
            }
        }
        catch (HttpError ex)
        {
            client.Send(Json(new { type = "error", error = ex.Message }));
        }
        catch (Exception ex)
        {
            AppLog.Error(Category, "Error processing WS message", ex);
        }
    }

    private void ReceiveText(WsClient client, JsonElement input)
    {
        string? requestId = GetString(input, "request_id");
        string? recordId = null;
        if (requestId != null)
        {
            if (!Guid.TryParseExact(requestId, "N", out var id))
                throw new HttpError(400, "无效的发送编号，请重新发送");
            recordId = id.ToString("N");
        }

        bool inserted = false;
        string content = (GetString(input, "content") ?? "").Trim();
        string sender = client.IsHost ? "pc" : "phone";
        void Reply(bool saved)
        {
            if (requestId != null) client.Send(Json(new { type = "text_receipt", request_id = requestId, saved }));
        }

        if (content.Length == 0)
        {
            Reply(false);
            return;
        }

        try
        {
            lock (_dataLock)
            {
                // Reuse the saved row when a connection drops after commit but before its receipt.
                var previous = recordId == null ? null : _db.GetById(recordId);
                if (previous != null)
                {
                    Reply(Equals(previous["msg_type"], "text") && Equals(previous["sender"], sender)
                        && Equals(previous["content"], content));
                    return;
                }

                var record = NewRecord(sender, "text", content, "", "", Encoding.UTF8.GetByteCount(content), "text/plain",
                    CleanDeviceName(GetString(input, "device")), CleanDeviceKind(GetString(input, "kind")), recordId);
                _db.Insert(record);
                inserted = true;
                Reply(true);
                Broadcast(new { type = "new_message", message = record });
            }
        }
        catch (SqliteException ex)
        {
            AppLog.Error(Category, "Could not save a text message", ex);
            if (requestId != null) Reply(false);
            else client.Send(Json(new { type = "error", error = "文字未能保存，请重试" }));
        }

        if (inserted && sender == "phone" && _autoClipboard) _ = _host.SetClipboardText(content);
    }

    // ------------------------------------------------------------------ data helpers

    private static Dictionary<string, object?> NewRecord(string sender, string msgType, string content,
        string fileName, string filePath, long fileSize, string mimeType, string deviceName = "", string deviceKind = "",
        string? id = null) => new()
    {
        ["id"] = id ?? Guid.NewGuid().ToString(),
        ["timestamp"] = NowMs(),
        ["sender"] = sender,
        ["msg_type"] = msgType,
        ["content"] = content,
        ["file_name"] = fileName,
        ["file_path"] = filePath,
        ["file_size"] = fileSize,
        ["mime_type"] = mimeType,
        ["thumb_path"] = "",
        ["thumb_size"] = 0L,
        ["device_name"] = deviceName,
        ["device_kind"] = deviceKind,
    };

    private (int Count, string? Warning) DeleteRecords(string? id)
    {
        lock (_dataLock)
        {
            if (id == null)
            {
                var result = StageDeletion([(_paths.FilesDir, true), (_paths.ThumbsDir, true)], _db.ClearAll);
                Broadcast(new { type = "messages_cleared", warning = result.Warning });
                return result;
            }

            var message = _db.GetById(id) ?? throw new HttpError(404, "记录不存在或已被删除");
            string? file = ManagedPath(_paths.FilesDir, message.GetValueOrDefault("file_path") as string);
            string? thumb = ManagedPath(_paths.ThumbsDir, message.GetValueOrDefault("thumb_path") as string);
            var deleted = StageDeletion([(file, false), (thumb, false)], () =>
            {
                int count = _db.Delete(id);
                if (count == 0) throw new HttpError(409, "删除未完成，请刷新记录后重试");
                return count;
            });
            Broadcast(new { type = "message_deleted", id, warning = deleted.Warning });
            return deleted;
        }
    }

    private (int Count, string? Warning) StageDeletion((string? Path, bool Directory)[] targets, Func<int> commit)
    {
        string staging = Path.Combine(_paths.DataDir, ".delete-" + Guid.NewGuid().ToString("N"));
        var moved = new List<(string Path, string Staged, bool Directory)>();
        int count;
        try
        {
            foreach (var (path, directory) in targets)
            {
                if (path == null) continue;
                try { File.GetAttributes(path); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }

                string staged = Path.Combine(staging, Path.GetRelativePath(_paths.DataDir, path));
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                if (directory) Directory.Move(path, staged);
                else File.Move(path, staged);
                moved.Add((path, staged, directory));
            }
            count = commit();
        }
        catch (Exception ex)
        {
            AppLog.Error(Category, "Could not delete records and attachments", ex);
            bool restored = true;
            for (int i = moved.Count - 1; i >= 0; i--)
            {
                var (path, staged, directory) = moved[i];
                try
                {
                    if (directory) Directory.Move(staged, path);
                    else File.Move(staged, path);
                }
                catch (Exception restoreError)
                {
                    restored = false;
                    AppLog.Error(Category, $"Restore failed for {path}. Kept the original in {staged}", restoreError);
                }
            }
            if (restored) RemoveDeletionStaging(staging);
            throw new HttpError(409, restored
                ? "删除未完成。请检查附件是否被占用以及存储状态后重试。"
                : "删除未完成。部分附件保存在暂存目录，请在电脑的运行日志查看位置。");
        }

        string? warning = RemoveDeletionStaging(staging) ? null
            : "记录已删除，暂存文件清理失败。请在电脑的运行日志查看位置。";
        return (count, warning);
    }

    private static bool RemoveDeletionStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn(Category, $"Could not remove staged deletion directory {staging}", ex);
            return false;
        }
    }

    private static string SafeFileName(string? raw)
    {
        string name = (raw ?? "").Replace('\\', '/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name.Substring(slash + 1);

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name) sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        name = sb.ToString().Trim().TrimEnd('.', ' ');
        return name.Length == 0 ? "unnamed_file" : name;
    }

    /// <summary>Splits "name.ext" (leading dots are not an extension, e.g. ".bashrc").</summary>
    private static (string Stem, string Ext) SplitExt(string name)
    {
        int dot = name.LastIndexOf('.');
        if (dot <= 0 || name.Substring(0, dot).TrimStart('.').Length == 0) return (name, "");
        return (name.Substring(0, dot), name.Substring(dot));
    }

    private static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => value.GetDouble() != 0,
        JsonValueKind.String => (value.GetString() ?? "").Length > 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => false,
    };

    private static void DeleteQuietly(string? path)
    {
        if (path == null) return;
        try { File.Delete(path); } catch { }
    }
}
