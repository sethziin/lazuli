using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Lazuli.Diagnostics;
using Lazuli.UI.Services;

internal static class DiagnosticsTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static Task OutputAsync()
    {
        var store = new DiagnosticStore("test", "test");
        for (var i = 1; i <= 1010; i++) store.Append("Info", i.ToString(), DateTimeOffset.UtcNow);
        var page = store.ReadOutput(0, 3);
        Require(page.HistoryGap && page.FirstAvailableSequence == 11 && page.LatestSequence == 1010, "Retention gap was lost.");
        Require(page.Lines.Select(x => x.Sequence).SequenceEqual(new long[] { 11, 12, 13 }) && page.NextCursor == 13 && page.HasMore,
            "Page ordering or cursor is invalid.");
        var next = store.ReadOutput(page.NextCursor, 2);
        Require(next.Lines[0].Sequence == 14 && !next.HistoryGap, "Paging repeated or lost a line.");
        page.Lines[0] = page.Lines[0] with { Text = "mutated" };
        Require(store.ReadOutput(0, 1).Lines[0].Text == "11", "Reader mutated the store.");
        var text = new string('a', DiagnosticStore.MaxTextLength - 1) + "😀";
        store.Append("Warning", text, DateTimeOffset.UtcNow);
        var tail = store.ReadOutput(1010).Lines.Single();
        Require(tail.Truncated && tail.Text.Length == DiagnosticStore.MaxTextLength - 1
            && !char.IsSurrogate(tail.Text[^1]), "Truncation split a Unicode surrogate pair.");
        Require(store.Status.RetainedLines == DiagnosticStore.Capacity, "Buffer exceeded its bound.");
        foreach (var invalid in new[] { 0, 101, int.MaxValue })
        {
            try { store.ReadOutput(0, invalid); throw new Exception("Invalid page size was accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
        return Task.CompletedTask;
    }

    public static Task CursorsAsync()
    {
        var store = new DiagnosticStore("test", "test");
        store.Append("Info", "before clear", DateTimeOffset.UtcNow);
        var session = store.Status.SessionId;
        store.ClearOutput();
        var empty = store.ReadOutput();
        Require(empty.Lines.Length == 0 && empty.NextCursor == 1 && empty.HistoryGap && !empty.HasMore, "Clear left a stale cursor.");
        store.Append("Info", "after clear", DateTimeOffset.UtcNow);
        var page = store.ReadOutput(empty.NextCursor);
        Require(page.Lines.Single().Sequence == 2 && !page.HistoryGap && page.SessionId == session, "Clear reset sequence or identity.");
        Require(new DiagnosticStore("test", "test").Status.SessionId != session, "Sessions share an identity.");
        try { store.ReadOutput(3); throw new Exception("Cursor from a newer session was accepted."); }
        catch (ArgumentException) { }
        return Task.CompletedTask;
    }

    public static async Task ProtocolAsync()
    {
        var channel = Guid.NewGuid().ToString("N");
        var store = new DiagnosticStore("test", channel);
        store.Append("Info", "synthetic", DateTimeOffset.UtcNow);
        await using var server = new DiagnosticServer(store, channel);
        var client = new DiagnosticClient(channel);
        var status = await client.QueryAsync(new("status"));
        Require(status.GetProperty("sessionId").GetString() == store.Status.SessionId, "Pipe returned the wrong store.");
        try { await client.QueryAsync(new("execute")); throw new Exception("Non-diagnostic command was accepted."); }
        catch (InvalidDataException) { }
        try { await client.QueryAsync(new("output", -1)); throw new Exception("Invalid cursor was accepted."); }
        catch (InvalidDataException) { }

        using (var raw = new NamedPipeClientStream(".", DiagnosticProtocol.PipeName(channel), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await raw.ConnectAsync(ct.Token);
            var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, DiagnosticProtocol.MaxRequestBytes + 1);
            await raw.WriteAsync(header, ct.Token); await raw.FlushAsync(ct.Token);
            var reply = await DiagnosticProtocol.ReadAsync<DiagnosticReply>(raw, DiagnosticProtocol.MaxReplyBytes, ct.Token);
            Require(reply.Error is not null && reply.Data is null, "Oversized frame was accepted.");
        }
        Require((await client.QueryAsync(new("output"))).GetProperty("lines").GetArrayLength() == 1,
            "Bad requests disrupted later readers.");
        await server.DisposeAsync();
        using var stop = new CancellationTokenSource(150);
        try { await client.QueryAsync(new("status"), stop.Token); throw new Exception("Stopped server remained available."); }
        catch (OperationCanceledException) { }
        // Re-enabling the feature must work immediately, without a background listener reclaiming the pipe.
        for (var i = 0; i < 15; i++)
        {
            var previous = new DiagnosticServer(new DiagnosticStore("previous", channel), channel);
            await client.QueryAsync(new("status"));
            previous.Dispose();
            await using var restarted = new DiagnosticServer(new DiagnosticStore("restart", channel), channel);
            await previous.Completion;
            Require((await client.QueryAsync(new("status"))).GetProperty("appVersion").GetString() == "restart",
                "Re-enabled server returned stale application state.");
            restarted.Dispose();
        }
    }

    public static Task SettingsAsync()
    {
        var settings = new AppSettings();
        Require(!settings.DiagnosticsMcpEnabled, "MCP diagnostics is on by default.");
        settings.DiagnosticsMcpEnabled = true;
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Require(copy.DiagnosticsMcpEnabled, "MCP preference was not serialized.");
        settings.CopyFrom(new AppSettings());
        Require(!settings.DiagnosticsMcpEnabled, "Reset defaults kept diagnostics enabled.");
        return Task.CompletedTask;
    }

    public static async Task McpAsync()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Lazuli.slnx"))) repo = repo.Parent;
        Require(repo is not null, "Cannot locate repository for the MCP integration test.");
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var output = Path.Combine(repo!.FullName, "src", "Lazuli.Diagnostics.Mcp", "bin", configuration, "net10.0");
        var dll = Path.Combine(output, "Lazuli.Diagnostics.Mcp.dll");
        if (!File.Exists(dll)) dll = Path.Combine(output, "win-x64", "Lazuli.Diagnostics.Mcp.dll");
        Require(File.Exists(dll), "MCP server was not built.");
        var channel = Guid.NewGuid().ToString("N");
        var store = new DiagnosticStore("synthetic-test", channel);
        store.Append("Info", "synthetic MCP output", DateTimeOffset.UtcNow);
        await using var server = new DiagnosticServer(store, channel);
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        };
        start.ArgumentList.Add(dll); start.ArgumentList.Add("--channel"); start.ArgumentList.Add(channel);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<JsonElement> Request(int id, string method, object parameters)
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));
            await process.StandardInput.FlushAsync(timeout.Token);
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(timeout.Token)
                    ?? throw new Exception("MCP host exited: " + await errors);
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("id", out var responseId) && responseId.GetInt32() == id)
                    return json.RootElement.Clone();
            }
        }
        static JsonElement ToolData(JsonElement response)
        {
            var result = response.GetProperty("result");
            Require(!result.TryGetProperty("isError", out var error) || !error.GetBoolean(), "MCP tool failed: " + result);
            var text = result.GetProperty("content").EnumerateArray().First(x => x.GetProperty("type").GetString() == "text")
                .GetProperty("text").GetString()!;
            using var parsed = JsonDocument.Parse(text);
            return parsed.RootElement.Clone();
        }
        try
        {
            var initialized = await Request(1, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "Lazuli regression", version = "1.0" } });
            Require(initialized.TryGetProperty("result", out _), "MCP initialization failed.");
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            var list = await Request(2, "tools/list", new { });
            var tools = list.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
            Require(tools.Length == 2 && tools.All(t => t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()),
                "MCP exposes additional tools or omits read-only annotations.");
            var status = ToolData(await Request(3, "tools/call", new { name = "lazuli_get_status", arguments = new { } }));
            Require(status.GetProperty("sessionId").GetString() == store.Status.SessionId, "MCP read the wrong session.");
            var page = ToolData(await Request(4, "tools/call", new { name = "lazuli_read_output", arguments = new { afterSequence = 0, limit = 1 } }));
            Require(page.GetProperty("lines")[0].GetProperty("text").GetString() == "synthetic MCP output", "MCP output was not forwarded.");
            var unknown = await Request(5, "tools/call", new { name = "execute", arguments = new { } });
            Require(unknown.TryGetProperty("error", out _) || unknown.GetProperty("result").GetProperty("isError").GetBoolean(),
                "An unavailable command was accepted.");
            await server.DisposeAsync();
            var disabled = await Request(6, "tools/call", new { name = "lazuli_get_status", arguments = new { } });
            Require(disabled.GetProperty("result").GetProperty("isError").GetBoolean(), "Disconnected application was reported as available.");
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Require(process.ExitCode == 0, "MCP host did not shut down cleanly: " + await errors);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }
}
