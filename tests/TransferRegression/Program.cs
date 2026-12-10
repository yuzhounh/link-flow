using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

// A real server in an isolated directory; no desktop window, clipboard or user messages.
var assembly = Assembly.Load("LinkFlow");
var pathsType = assembly.GetType("LinkFlow.AppPaths", true)!;
var serverType = assembly.GetType("LinkFlow.LinkFlowServer", true)!;
var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "linkflow-transfer-test-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(Path.Combine(root, "static"));
Directory.CreateDirectory(Path.Combine(root, "data"));
File.WriteAllText(Path.Combine(root, "data", "config.json"), "{\"pairing_token\":\"test-pairing-token-0123456789abcdef\"}");
var paths = Activator.CreateInstance(pathsType, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { root }, null)!;
var server = Activator.CreateInstance(serverType, new object?[] { paths, null })!;
try {
    File.WriteAllText(Path.Combine(root, "static", "index.html"), "project");
    string daily = Path.Combine(root, "dist", "daily");
    Directory.CreateDirectory(Path.Combine(daily, "static"));
    File.WriteAllText(Path.Combine(daily, "static", "index.html"), "nearby static");
    var findPaths = pathsType.GetMethod("Find")!;
    var resolvedRoot = pathsType.GetProperty("Root")!;
    Check((string)resolvedRoot.GetValue(findPaths.Invoke(null, [daily]))! == daily, "portable layout must still work");
    File.WriteAllText(Path.Combine(daily, "LinkFlow.root"), root);
    Check((string)resolvedRoot.GetValue(findPaths.Invoke(null, [daily]))! == root,
        "daily marker must resolve the original project even when static is beside the executable");
    Console.WriteLine("PASS: daily root is pinned and the portable layout still resolves");

    await (Task)serverType.GetMethod("StartAsync")!.Invoke(server, [true])!;
    int port = (int)serverType.GetProperty("Port")!.GetValue(server)!;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    string baseUrl = $"http://127.0.0.1:{port}";
    using var receiver = new ClientWebSocket();
    await receiver.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), timeout.Token);
    using (var connected = await ReadEvent(receiver, timeout.Token))
        Check(connected.RootElement.GetProperty("online_devices").GetInt32() == 0, "the local window is not a peer");
    using var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = async (_, token) => {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), token);
        return new NetworkStream(socket, ownsSocket: true);
    } };
    using var client = new HttpClient(handler);
    const string token = "test-pairing-token-0123456789abcdef";
    client.DefaultRequestHeaders.Add("X-LinkFlow-Token", token);
    using (var peer = new ClientWebSocket())
    {
        peer.Options.SetRequestHeader("X-LinkFlow-Token", token);
        await peer.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), client, timeout.Token);
        using var joined = await ReadEvent(receiver, timeout.Token);
        Check(joined.RootElement.GetProperty("online_devices").GetInt32() == 1, "a paired device must count as online");
        peer.Abort();
        using var left = await ReadEvent(receiver, timeout.Token);
        Check(left.RootElement.GetProperty("online_devices").GetInt32() == 0, "the closed peer must be removed");
    }
    Console.WriteLine("PASS: paired device joins and leaves update the desktop count");

    byte[] payload = new byte[512 * 1024]; new Random(9).NextBytes(payload);
    client.DefaultRequestHeaders.Add("X-LinkFlow-File-Size", payload.Length.ToString());
    client.DefaultRequestHeaders.Add("X-LinkFlow-Upload-Id", Guid.NewGuid().ToString("N"));
    var continueUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var hostClient = new HttpClient(new HttpClientHandler { UseProxy = false });
    using var form = new MultipartFormDataContent();
    form.Add(new StringContent("Test phone"), "device");
    const string fileName = "原稿 #1+50%&.bin";
    form.Add(new SlowContent(payload, continueUpload.Task), "file", fileName);
    var upload = client.PostAsync($"{baseUrl}/api/upload", form, timeout.Token);
    var percentages = new List<int>();
    string? savedPath = null;
    string? recordId = null;
    while (savedPath == null) {
        using var message = await ReadEvent(receiver, timeout.Token);
        var json = message.RootElement;
        if (json.GetProperty("type").GetString() == "file_receiving")
        {
            percentages.Add(json.GetProperty("percent").GetInt32());
            if (!continueUpload.Task.IsCompleted)
            {
                try
                {
                    using var stopped = await hostClient.PostAsync($"{baseUrl}/api/system/shutdown", null, timeout.Token);
                    Check(stopped.StatusCode == HttpStatusCode.Conflict, "shutdown must wait for an active upload");
                }
                finally { continueUpload.SetResult(); }
            }
        }
        if (json.GetProperty("type").GetString() == "new_message") {
            if (json.GetProperty("message").GetProperty("sender").GetString() != "phone") throw new Exception("sender mismatch");
            if (!json.TryGetProperty("transfer_id", out _)) throw new Exception("missing transfer correlation");
            var row = json.GetProperty("message");
            savedPath = row.GetProperty("file_path").GetString();
            recordId = row.GetProperty("id").GetString();
            Check(row.GetProperty("file_name").GetString() == fileName, "original name changed");
        }
    }
    using var response = await upload;
    response.EnsureSuccessStatusCode();
    if (!percentages.Contains(0) || !percentages.Any(p => p > 0 && p < 100)) throw new Exception("no real intermediate progress");
    if (!File.ReadAllBytes(Path.Combine(root, "data", "files", savedPath!)).SequenceEqual(payload)) throw new Exception("received bytes differ");
    Console.WriteLine("PASS: phone upload reports real progress and finishes after a refused shutdown");

    using var retry = new MultipartFormDataContent();
    retry.Add(new ByteArrayContent(payload), "file", fileName);
    using var retryResponse = await client.PostAsync($"{baseUrl}/api/upload", retry, timeout.Token);
    retryResponse.EnsureSuccessStatusCode();
    using var retryRecord = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync(timeout.Token));
    using var afterRetry = JsonDocument.Parse(await client.GetStringAsync($"{baseUrl}/api/messages", timeout.Token));
    Check(retryRecord.RootElement.GetProperty("message").GetProperty("id").GetString() == recordId
        && afterRetry.RootElement.GetProperty("messages").GetArrayLength() == 1,
        "retrying the same upload must return the saved record exactly once");
    client.DefaultRequestHeaders.Remove("X-LinkFlow-Upload-Id");
    Console.WriteLine("PASS: upload retry reuses the saved record");

    string fileUrl = $"{baseUrl}/files/{string.Join('/', savedPath!.Split('/').Select(Uri.EscapeDataString))}";
    Check((await client.GetByteArrayAsync(fileUrl, timeout.Token)).SequenceEqual(payload),
        "an encoded filename must retrieve the original bytes");
    using var publicClient = new HttpClient(handler, disposeHandler: false);
    using var shareResponse = await client.PostAsJsonAsync($"{baseUrl}/api/attachment-share", new { id = recordId }, timeout.Token);
    shareResponse.EnsureSuccessStatusCode();
    using var share = JsonDocument.Parse(await shareResponse.Content.ReadAsStringAsync(timeout.Token));
    string shareUrl = baseUrl + share.RootElement.GetProperty("share_path").GetString();
    using (var sharedFile = await publicClient.GetAsync(shareUrl, timeout.Token))
    {
        sharedFile.EnsureSuccessStatusCode();
        Check(sharedFile.Content.Headers.ContentDisposition?.DispositionType == "attachment"
            && (await sharedFile.Content.ReadAsByteArrayAsync(timeout.Token)).SequenceEqual(payload),
            "a scoped link must deliver the selected attachment");
    }
    using var privateHistory = await publicClient.GetAsync($"{baseUrl}/api/messages", timeout.Token);
    Check(privateHistory.StatusCode == HttpStatusCode.Unauthorized, "history still requires a paired client");
    var protector = (ITimeLimitedDataProtector)serverType.GetField("_attachmentShareProtector",
        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
    string expired = protector.Protect($"original:{recordId}", DateTimeOffset.UtcNow.AddMinutes(-1));
    using var expiredResponse = await publicClient.GetAsync($"{baseUrl}/share/{expired}", timeout.Token);
    Check(expiredResponse.StatusCode == HttpStatusCode.NotFound, "expired shares must be rejected");
    using var deleted = await client.DeleteAsync($"{baseUrl}/api/messages?id={recordId}", timeout.Token);
    deleted.EnsureSuccessStatusCode();
    using var removedShare = await publicClient.GetAsync(shareUrl, timeout.Token);
    Check(removedShare.StatusCode == HttpStatusCode.NotFound, "shares of deleted attachments must stop working");
    using var replacement = new MultipartFormDataContent();
    replacement.Add(new ByteArrayContent(payload), "file", fileName);
    using var replacementResponse = await client.PostAsync($"{baseUrl}/api/upload", replacement, timeout.Token);
    replacementResponse.EnsureSuccessStatusCode();
    using var replacementRecord = JsonDocument.Parse(await replacementResponse.Content.ReadAsStringAsync(timeout.Token));
    var newFile = replacementRecord.RootElement.GetProperty("message");
    Check(newFile.GetProperty("file_name").GetString() == fileName && newFile.GetProperty("file_path").GetString() != savedPath,
        "same-name replacement must keep the name and use a new attachment address");
    Console.WriteLine("PASS: special-character filename, scoped and expired shares, and same-name replacement");

    string textId = Guid.NewGuid().ToString("N");
    Check(await SendText(receiver, textId, timeout.Token), "text save must be acknowledged");
    receiver.Abort();
    using var reconnected = new ClientWebSocket();
    await reconnected.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), timeout.Token);
    Check(await SendText(reconnected, textId, timeout.Token), "a retry after reconnect must be acknowledged");
    using var history = JsonDocument.Parse(await client.GetStringAsync($"{baseUrl}/api/messages", timeout.Token));
    Check(history.RootElement.GetProperty("messages").EnumerateArray().Count(
        row => row.GetProperty("content").GetString() == "fixture draft") == 1,
        "retry must not insert a second record");
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(root, "data", "messages.db"), Pooling = false }.ToString()))
    {
        db.Open();
        using var reject = db.CreateCommand();
        reject.CommandText = "CREATE TRIGGER reject_text BEFORE INSERT ON messages WHEN NEW.msg_type = 'text' BEGIN SELECT RAISE(ABORT, 'fixture save failure'); END";
        reject.ExecuteNonQuery();
    }
    Check(!await SendText(reconnected, Guid.NewGuid().ToString("N"), timeout.Token), "a failed write must be reported to the sender");
    Console.WriteLine("PASS: text receipts, retry deduplication across reconnect, and write failure");
    reconnected.Abort();
} finally {
    await (Task)serverType.GetMethod("StopAsync")!.Invoke(server, null)!;
    var allowed = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(root).StartsWith("linkflow-transfer-test-")) Directory.Delete(root, true);
}
static async Task<bool> SendText(ClientWebSocket socket, string requestId, CancellationToken token) {
    var bytes = JsonSerializer.SerializeToUtf8Bytes(new { type = "text", request_id = requestId, content = "fixture draft" });
    await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
    while (true)
    {
        using var response = await ReadEvent(socket, token);
        var data = response.RootElement;
        if (data.GetProperty("type").GetString() == "text_receipt" && data.GetProperty("request_id").GetString() == requestId)
            return data.GetProperty("saved").GetBoolean();
    }
}
static void Check(bool condition, string failure) {
    if (!condition) throw new InvalidOperationException(failure);
}
static async Task<JsonDocument> ReadEvent(ClientWebSocket socket, CancellationToken token) {
    using var output = new MemoryStream(); var buffer = new byte[8192]; WebSocketReceiveResult result;
    do { result = await socket.ReceiveAsync(buffer, token); output.Write(buffer, 0, result.Count); } while (!result.EndOfMessage);
    return JsonDocument.Parse(output.ToArray());
}
sealed class SlowContent(byte[] data, Task continueUpload) : HttpContent {
    protected override bool TryComputeLength(out long length) { length = data.Length; return true; }
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) {
        for (int i = 0; i < data.Length; i += 16384)
        {
            await stream.WriteAsync(data.AsMemory(i, Math.Min(16384, data.Length - i)));
            await stream.FlushAsync();
            if (i == 0) await continueUpload.WaitAsync(TimeSpan.FromSeconds(8));
            await Task.Delay(40);
        }
    }
}
