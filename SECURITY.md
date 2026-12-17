# Security policy

Sharpite is a development preview. Security fixes target the current `main` branch. Check the [platform coverage](https://shadowninex.github.io/Sharpite/implementation/) before distributing an app.

## Report a vulnerability

[Report privately on GitHub](https://github.com/ShadowNineX/Sharpite/security/advisories/new). Keep vulnerability details out of public issues, discussions and pull requests.

Include as much of the following as you can safely share.

- The affected commit or package version, OS, CPU architecture and browser backend.
- What an app or page could do, what permissions it had, and what boundary you expected to hold.
- Minimal steps using your own disposable app and synthetic data.
- Any known mitigation or relevant logs with personal data and credentials removed.

Examples include a remote page reaching an ungranted C# method, messages crossing document boundaries or files outside the packaged frontend becoming accessible. Coordinate disclosure through the advisory so maintainers can investigate privately.

## Shipping apps

Read the [security guide](https://shadowninex.github.io/Sharpite/security/) for navigation rules, bridge allowlists and Content Security Policy. Use trusted frontend assets. Grant each window the smallest set of desktop capabilities it needs. Keep browser sandboxing enabled and update bundled Chromium with your app. Treat credentials embedded in client code or binaries as accessible to anyone who can run the app.
