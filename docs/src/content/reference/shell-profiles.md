# Named shell launch profiles

For a registered command, the app may define named working-directory and environment settings. A local window must receive both the command operation grant and a separate grant for each profile it can select.

```csharp
builder.RegisterCommand("worker", "sidecars/worker", options =>
{
    options.AddProfile("reports", profile =>
    {
        profile.WorkingDirectory = "reports";
        profile.Environment["OUTPUT_MODE"] = "summary";
    });
});
builder.MainWindow(window => window.AllowCommand("worker", ShellAccess.Execute)
    .AllowCommandProfile("worker", "reports"));
```

```ts
const output = await desktop.shell.execute('worker', { profile: 'reports' });
```

The host resolves profile directories at registration. Profile environment values overlay the command's explicit environment; the rest of the parent environment is not inherited, apart from the existing Windows `SystemRoot` handling. The executable, fixed arguments and argument validator remain those of the registered command. Profiles do not grant execute, spawn, input or kill access on their own. An unknown or ungranted profile is forbidden. Omitting `profile` retains the existing command launch behavior. Page-supplied paths and environment variables are not accepted as launch settings.
