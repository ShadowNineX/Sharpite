// Compiled into an app only for desktop Debug builds with SharpiteAutomation=true.
#if SHARPITE_AUTOMATION
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sharpite;

/// <summary>Requests a test operation from a local page that registered the automation handler.</summary>
public sealed record SharpiteAutomation(string Command, string ArgumentsJson) : IRequest<string>;

internal static class SharpiteAutomationSession
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void EnableAutomation(this SharpiteApp app)
    {
        if (Environment.GetEnvironmentVariable("SHARPITE_AUTOMATION_TRANSPORT") != "stdio" ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected) return;
        app.WindowReady += Start;
        void Start(Window window)
        {
            if (window.Name != "main" || !app.ListWindowNames().Contains(window.Name)) return;
            app.WindowReady -= Start;
            _ = Task.Run(() => ServeAsync(app, app.Stopping));
        }
    }

    private static async Task ServeAsync(SharpiteApp app, CancellationToken token)
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
            void Reply(object value) => Console.WriteLine("SHARPITE_AUTOMATION " + JsonSerializer.Serialize(value, Json));
            async Task RespondAsync(int id, string command, JsonElement arguments)
            {
                object response;
                try
                {
                    var result = await ExecuteAsync(app, command, arguments, token);
                    response = new { id, result };
                }
                catch (Exception ex) { response = new { id, error = ex.Message }; }
                if (token.IsCancellationRequested) return;
                try { Reply(response); }
                catch (IOException) { app.Quit(); }
            }
            var waits = new List<Task>();
            Reply(new { ready = true });
            while (await input.ReadLineAsync(token) is { } line)
            {
                if (line.Length > 256 * 1024) break;
                using var message = JsonDocument.Parse(line);
                var call = message.RootElement;
                int id = call.GetProperty("id").GetInt32();
                var command = call.GetProperty("command").GetString() ?? throw new InvalidDataException();
                var arguments = call.GetProperty("arguments");
                if (command is "wait_for_event" or "wait_for")
                {
                    // A later input or event call may be what resolves this wait.
                    waits.RemoveAll(task => task.IsCompleted);
                    if (waits.Count >= 16) Reply(new { id, error = "Too many pending waits." });
                    else waits.Add(RespondAsync(id, command, arguments.Clone()));
                }
                else await RespondAsync(id, command, arguments);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Console.Error.WriteLine("Automation session ended: " + ex.GetType().Name); }
        finally { if (!token.IsCancellationRequested) app.Quit(); }
    }

    private static async Task<object> ExecuteAsync(SharpiteApp app, string command, JsonElement args, CancellationToken token)
    {
        var names = app.ListWindowNames();
        if (command == "app_info")
            return new { runtime = RuntimeInformation.RuntimeIdentifier, windows = names };
        if (command == "windows_list")
            return await Task.WhenAll(names.Select(name => app.GetWindow(name).GetStateAsync()));

        var target = args.TryGetProperty("window", out var value) ? value.GetString() : "main";
        if (target is null || !names.Contains(target)) throw new InvalidOperationException("Unknown local window.");
        var window = app.GetWindow(target);
        if (command != "window_control")
        {
            var parameters = args.Deserialize<Dictionary<string, JsonElement>>() ?? throw new InvalidDataException();
            parameters.Remove("window");
            var request = new SharpiteAutomation(command, JsonSerializer.Serialize(parameters));
            // WindowReady can precede the page's deferred module. Only no_handler
            // confirms that the command was never dispatched to an application handler.
            long deadline = Environment.TickCount64 + 5000;
            while (true)
            {
                try
                {
                    var result = await window.RequestAsync(request, token);
                    return JsonSerializer.Deserialize<JsonElement>(result);
                }
                catch (InvalidOperationException ex) when (ex.Message == "Frontend handler missing." &&
                    Environment.TickCount64 < deadline)
                {
                    await Task.Delay(50, token);
                }
            }
        }

        if (args.GetProperty("action").GetString() == "devtools")
        {
            await window.OpenDevToolsAsync();
            return true;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Dispatch(() =>
        {
            try
            {
                if (!ReferenceEquals(app.GetWindow(target), window)) throw new InvalidOperationException("Window was replaced.");
                Control(window, args);
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        await completion.Task.WaitAsync(token);
        return true;
    }

    private static void Control(Window window, JsonElement args)
    {
        int Number(string key) => args.GetProperty(key).GetInt32();
        bool Enabled() => args.GetProperty("enabled").GetBoolean();
        switch (args.GetProperty("action").GetString())
        {
            case "show": window.Show(); break;
            case "hide": window.Hide(); break;
            case "focus": window.Focus(); break;
            case "minimize": window.Minimize(); break;
            case "maximize": window.Maximize(); break;
            case "restore": window.Restore(); break;
            case "resize": window.SetSize(Number("width"), Number("height")); break;
            case "move": window.SetPosition(Number("x"), Number("y")); break;
            case "center": window.Center(); break;
            case "fullscreen": window.SetFullscreen(Enabled()); break;
            case "resizable": window.SetResizable(Enabled()); break;
            case "alwaysOnTop": window.SetAlwaysOnTop(Enabled()); break;
            case "decorations": window.SetDecorations(Enabled()); break;
            case "title": window.SetTitle(args.GetProperty("title").GetString() ?? ""); break;
            case "zoom": window.SetZoom(Number("percent")); break;
            case "back": window.GoBack(); break;
            case "forward": window.GoForward(); break;
            case "reload": window.Reload(); break;
            case "close": window.Close(); break;
            default: throw new InvalidOperationException("Unknown window action.");
        }
    }
}
#endif
