# Sharpite desktop plugin

Change `Plugin.Id` to a stable, unique ID before publishing. Build or pack this library with the matching Sharpite version. A consuming app registers it explicitly with `builder.UsePlugin(new Plugin())`. If a trusted page needs the sample service, the app must also call `builder.Expose<IPluginGreeting>()`; registration alone does not grant page access. Scope remote origins and desktop permissions separately. Plugins run as trusted application code.
