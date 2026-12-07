using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

// Exercise the real upload handler and SQLite in a private temporary directory.
// No listener, application UI, clipboard, existing data or user files are used.
var assembly = args.Length == 0 ? Assembly.Load("LinkFlow") : Assembly.LoadFrom(Path.GetFullPath(args[0]));
Console.WriteLine($"Testing {assembly.Location} (version {assembly.GetName().Version})");
var pathsType = assembly.GetType("LinkFlow.AppPaths", true)!;
var serverType = assembly.GetType("LinkFlow.LinkFlowServer", true)!;
var dbType = assembly.GetType("LinkFlow.MessageDb", true)!;
var tempRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "linkflow-upload-tests-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(Path.Combine(tempRoot, "data"));
try
{
    var paths = Activator.CreateInstance(pathsType, BindingFlags.Instance | BindingFlags.NonPublic,
        null, new object[] { tempRoot }, null)!;
    var dbPath = Path.Combine(tempRoot, "data", "messages.db");
    var database = Activator.CreateInstance(dbType, new object[] { dbPath })!;
    var server = Activator.CreateInstance(serverType, new object?[] { paths, null })!;
    serverType.GetField("_db", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(server, database);
    var upload = serverType.GetMethod("HandleUpload", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var filesRoot = Path.Combine(tempRoot, "data", "files");

    void Sql(string text)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = text; command.ExecuteNonQuery();
    }
    int CountRecords()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM messages";
        return Convert.ToInt32(command.ExecuteScalar());
    }
    async Task<DefaultHttpContext> Send(string filename, string text, bool fail = false, byte[]? bytes = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes ?? Encoding.UTF8.GetBytes(text)), "file", filename);
        using var body = new MemoryStream(await form.ReadAsByteArrayAsync());
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Method = "POST";
        context.Request.ContentType = form.Headers.ContentType!.ToString();
        context.Request.Body = body;
        context.Response.Body = new MemoryStream();
        try
        {
            await (Task)upload.Invoke(server, new object[] { context })!;
            Check(!fail, "SQLite rejection must propagate; no success response");
        }
        catch (SqliteException) when (fail)
        {
            Check(context.Response.Body.Length == 0, "Rejected upload must not return success");
        }
        Check(Directory.GetFiles(Path.Combine(tempRoot, "data", ".uploads")).Length == 0, "No .part file remains");
        return context;
    }
    var first = await Send("fixture.txt", "original");
    Check(first.Response.StatusCode == 200 && CountRecords() == 1, "Successful upload registers exactly once");
    var existing = Directory.GetFiles(filesRoot, "*", SearchOption.AllDirectories).Single();
    Check(File.ReadAllText(existing) == "original", "Successful upload bytes preserved");
    Console.WriteLine("PASS: successful upload persists file and database record");

    Sql("CREATE TRIGGER reject_upload BEFORE INSERT ON messages BEGIN SELECT RAISE(ABORT, 'fixture rejection'); END");
    await Send("new-file.txt", "rejected new file", fail: true);
    Check(Directory.GetFiles(filesRoot, "*", SearchOption.AllDirectories).SequenceEqual(new[] { existing }), "Failed registration must roll back the moved file");
    Check(CountRecords() == 1, "Failed registration adds no record");
    Console.WriteLine("PASS: database failure removes the final file and temporary file");

    await Send("fixture.txt", "rejected collision", fail: true);
    Check(Directory.GetFiles(filesRoot, "*", SearchOption.AllDirectories).SequenceEqual(new[] { existing }), "Rollback removes only the new collision file");
    Check(File.ReadAllText(existing) == "original" && CountRecords() == 1, "Old file and message remain intact");
    Sql("DROP TRIGGER reject_upload");
    await Send("fixture.txt", "retried upload");
    Check(CountRecords() == 2 && Directory.GetFiles(filesRoot, "*", SearchOption.AllDirectories).Length == 2, "Retry creates exactly one new file and record");
    Check(File.ReadAllText(existing) == "original", "Retry retains original bytes");
    Console.WriteLine("PASS: same-name rollback and successful retry preserve old data");

    // Large photo: original kept, compressed JPEG copy registered; small image: no copy.
    byte[] Png(int w, int h)
    {
        using var bmp = new System.Drawing.Bitmap(w, h);
        var rnd = new Random(1);
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            bmp.SetPixel(x, y, System.Drawing.Color.FromArgb(rnd.Next(256), rnd.Next(256), rnd.Next(256)));
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }
    var big = Png(1000, 700);
    var small = Png(20, 20);
    var thumbsRoot = Path.Combine(tempRoot, "data", "thumbs");
    var photo = await Send("photo.png", "", bytes: big);
    var photoJson = Encoding.UTF8.GetString(((MemoryStream)photo.Response.Body).ToArray());
    var thumbs = Directory.GetFiles(thumbsRoot, "*", SearchOption.AllDirectories);
    Check(thumbs.Length == 1 && thumbs[0].EndsWith("photo_compressed.jpg"), "Large photo gets one compressed copy");
    Check(new FileInfo(thumbs[0]).Length < big.Length, "Compressed copy is smaller than the original");
    Check(photoJson.Contains("photo_compressed.jpg") && photoJson.Contains("\"thumb_size\""), "Record carries thumb path and size");
    Check(Directory.GetFiles(filesRoot, "photo.png", SearchOption.AllDirectories).Single().Length > 0 &&
          new FileInfo(Directory.GetFiles(filesRoot, "photo.png", SearchOption.AllDirectories).Single()).Length == big.Length, "Original photo bytes preserved");
    await Send("tiny.png", "", bytes: small);
    Check(Directory.GetFiles(thumbsRoot, "*", SearchOption.AllDirectories).Length == 1, "Small image gets no compressed copy");
    Console.WriteLine("PASS: photo upload keeps original and adds compressed copy");
    Sql("INSERT INTO messages (id,timestamp,sender,msg_type,file_path) VALUES ('cursor-a',100,'pc','file','a'),('cursor-b',100,'pc','file','b'),('cursor-phone',100,'phone','file','c')");
    var afterMethod = dbType.GetMethod("GetFilesAfter")!;
    var firstPage = (List<Dictionary<string, object?>>)afterMethod.Invoke(database, new object[] { 100L, "", 1 })!;
    var secondPage = (List<Dictionary<string, object?>>)afterMethod.Invoke(database, new object[] { 100L, "cursor-a", 1 })!;
    Check((string)firstPage[0]["id"]! == "cursor-a" && (string)secondPage[0]["id"]! == "cursor-b", "Receive cursor handles timestamp ties");
    Console.WriteLine("PASS: automatic receive cursor pages tied timestamps and excludes phone uploads");

    using var firstRecord = JsonDocument.Parse(((MemoryStream)first.Response.Body).ToArray());
    var id = firstRecord.RootElement.GetProperty("message").GetProperty("id").GetString();
    var delete = serverType.GetMethod("DeleteRecords", BindingFlags.Instance | BindingFlags.NonPublic)!;
    int recordsBeforeDelete = CountRecords();
    using (new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        ExpectDeleteFailure(() => delete.Invoke(server, [id]));
    }
    Check(CountRecords() == recordsBeforeDelete && File.ReadAllText(existing) == "original",
        "a locked attachment must keep its record and bytes");

    Sql("CREATE TRIGGER reject_delete BEFORE DELETE ON messages BEGIN SELECT RAISE(ABORT, 'fixture rejection'); END");
    ExpectDeleteFailure(() => delete.Invoke(server, [id]));
    Check(CountRecords() == recordsBeforeDelete && File.ReadAllText(existing) == "original",
        "a rejected single delete must restore the original");
    ExpectDeleteFailure(() => delete.Invoke(server, [null]));
    Check(CountRecords() == recordsBeforeDelete && File.Exists(thumbs[0]) && File.ReadAllText(existing) == "original",
        "a rejected clear must restore original files and thumbnails");
    Sql("DROP TRIGGER reject_delete");
    Console.WriteLine("PASS: locked attachments and rejected deletions retain records and file contents");

    string rollbackFile = Path.Combine(filesRoot, "rollback fixture.txt");
    File.WriteAllText(rollbackFile, "preserve these bytes");
    var stage = serverType.GetMethod("StageDeletion", BindingFlags.Instance | BindingFlags.NonPublic)!;
    (string?, bool)[] targets = [(rollbackFile, false)];
    Func<int> blockRestore = () =>
    {
        File.WriteAllText(rollbackFile, "another file appeared");
        throw new IOException("fixture rejected the deletion");
    };
    ExpectDeleteFailure(() => stage.Invoke(server, [targets, blockRestore]));
    string kept = Directory.GetDirectories(Path.Combine(tempRoot, "data"), ".delete-*")
        .SelectMany(folder => Directory.GetFiles(folder, "rollback fixture.txt", SearchOption.AllDirectories)).Single();
    Check(File.ReadAllText(rollbackFile) == "another file appeared" && File.ReadAllText(kept) == "preserve these bytes",
        "when rollback is blocked, keep the staged original and the destination");
    Console.WriteLine("PASS: unsuccessful restoration keeps the staged original");
}
finally
{
    // This path was created above, is absolute, and must remain inside the temp directory.
    var allowedRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (tempRoot.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(tempRoot).StartsWith("linkflow-upload-tests-"))
        Directory.Delete(tempRoot, recursive: true);
}
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
static void ExpectDeleteFailure(Action action)
{
    try { action(); }
    catch (TargetInvocationException invoked) when (invoked.InnerException?.GetType().Name == "HttpError")
    {
        Check((int?)invoked.InnerException.GetType().GetProperty("Status")?.GetValue(invoked.InnerException) == 409,
            "failed deletions must report a conflict");
        return;
    }
    throw new InvalidOperationException("Deletion should have failed");
}
