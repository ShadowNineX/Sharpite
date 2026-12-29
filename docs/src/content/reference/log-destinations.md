---
title: File log destinations
---

# File log destinations

`AddLogFile` keeps its existing JSON Lines, UTC and numbered-archive defaults. Use `AddConfiguredLogFile` to configure another file destination independently:

```csharp
using Microsoft.Extensions.Logging;
using Sharpite;

var builder = SharpiteApp.CreateBuilder(args)
    .AddConfiguredLogFile("logs/diagnostics.log", new FileLogOptions
    {
        Minimum = LogLevel.Warning,
        Format = FileLogFormat.Text,
        TimeZone = FileLogTimeZone.Local,
        Rotation = FileLogRotation.Numbered,
        OpenStrategy = FileLogOpenStrategy.Rotate,
        MaxBytes = 4 * 1024 * 1024,
        Archives = 3,
        Filter = entry => entry.Category.StartsWith("MyApp.", StringComparison.Ordinal),
        TextFormatter = entry => $"{entry.Timestamp:O} [{entry.Level}] {entry.Category}: {entry.Message}"
    });
using var app = builder.Build();
app.Run();
```

The optional trusted `TextFormatter` receives a snapshot containing the timestamp, level, category, event, message and bounded structured fields. It runs on the file writer's background task; keep it fast and thread-safe. It applies only to `Text`, not JSON Lines. Without one, text records use an ISO timestamp, level, category and message. Carriage returns and newlines are escaped so each record occupies one line. A formatter failure drops that record and reports a generic warning without the exception text.

Set `Filter` to apply a trusted predicate to the record snapshot for this file. It runs on the file writer before formatting, opening or rotating the destination, and applies to both text and JSON Lines. Returning false affects only this destination. Other files, the host logger and webview listeners still use their own filters. A predicate failure drops the record from this file and reports a generic warning. [Tauri Log target configuration](https://docs.rs/tauri-plugin-log/2.10.2/tauri_plugin_log/struct.Target.html).

`TimeZone` selects UTC or the system local time for each destination's record timestamps. `Numbered` rotation retains up to `Archives` older files (`.1`, `.2`, and so on). `KeepOne` truncates the active file when it reaches the size limit and creates no archives; existing archives from earlier configurations are not removed. Newly written files are bounded by `MaxBytes`, and `Archives` is limited to 0–32. A pre-existing oversized file can be retained as an archive on the next rotation. Records larger than the limit are dropped. A custom formatter can allocate memory before returning, so it must also bound its own work.

`OpenStrategy` defaults to `Append`. Set it to `Rotate` to start a fresh log on the first accepted write of a session. `Numbered` then retains the nonempty previous file up to the configured archive count. `KeepOne` or zero archives discards it. Missing and empty files produce no archive.

Use `KeepAll` to retain each rotated file. The writer adds a UTC timestamp and a unique suffix to each archive. The active file still follows `MaxBytes`. `Archives` applies only to numbered rotation. With `KeepAll`, configure external retention if the destination must stay within a total disk budget.

File logs use a bounded queue and may drop older records under load. Paths are relative to the application directory unless absolute, and the destination uses a lock file to prevent competing writers. Select paths and retention according to the sensitivity of the data being logged.
