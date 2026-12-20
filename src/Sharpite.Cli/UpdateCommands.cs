using System.CommandLine;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite.Cli;

internal static class UpdateCommands
{
    private const string SigningKey = "SHARPITE_UPDATE_SIGNING_KEY";

    internal static Command Create() => new("update", "Publish signed application updates.")
    {
        Sign(), PublicKey()
    };

    private static Command Sign()
    {
        var appId = new Option<string>("--app-id") { Required = true, Description = "Application ID pinned by the updater." };
        var target = new Option<string>("--target") { Required = true, Description = "Distribution target pinned by the updater." };
        var version = new Option<string>("--version") { Required = true, Description = "Semantic release version." };
        var input = new Option<string>("--input") { Required = true, Description = "Packaged release artifact." };
        var url = new Option<string>("--url") { Required = true, Description = "Public HTTPS URL for the final artifact." };
        var output = new Option<string>("--output", "-o") { Required = true, Description = "New signed release manifest file." };
        var notes = new Option<string>("--notes") { Description = "Optional UTF-8 release notes file." };
        var command = new Command("sign", $"Create a signed manifest using the P-256 key in {SigningKey}.")
        {
            appId, target, version, input, url, output, notes
        };
        command.SetAction(async (result, token) =>
        {
            using var key = ReadKey();
            await using var artifact = File.OpenRead(result.GetRequiredValue(input));
            var size = artifact.Length;
            var hash = await SHA256.HashDataAsync(artifact, token);
            if (artifact.Length != size) throw new IOException("The artifact changed while being read.");
            var release = new UpdateManifest(1, result.GetRequiredValue(appId), result.GetRequiredValue(target),
                result.GetRequiredValue(version), result.GetRequiredValue(url), size, Convert.ToHexStringLower(hash),
                await ReadNotesAsync(result.GetValue(notes), token));
            var manifest = release.Sign(key);
            var destination = Path.GetFullPath(result.GetRequiredValue(output));
            if (Path.Exists(destination)) throw new IOException("The signed manifest destination already exists.");
            var directory = Path.GetDirectoryName(destination) ?? throw new IOException("Expected a manifest file path.");
            var pending = Path.Combine(directory, $".sharpite-update-{Guid.NewGuid():N}.tmp");
            var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                await using (stream)
                {
                    await stream.WriteAsync(manifest, token);
                }
                token.ThrowIfCancellationRequested();
                File.Move(pending, destination);
            }
            finally { File.Delete(pending); }
            Console.WriteLine(destination);
            return 0;
        });
        return command;
    }

    private static Command PublicKey()
    {
        var command = new Command("public-key", $"Print only the public key for the signing key in {SigningKey}.");
        command.SetAction(_ =>
        {
            using var key = ReadKey();
            Console.WriteLine(key.ExportSubjectPublicKeyInfoPem());
        });
        return command;
    }

    private static ECDsa ReadKey()
    {
        var pem = Environment.GetEnvironmentVariable(SigningKey);
        if (pem is not { Length: > 0 and <= 4096 }) throw new InvalidOperationException($"Set {SigningKey} to a P-256 private key PEM.");
        var text = pem.AsSpan().Trim();
        if (!PemEncoding.TryFind(text, out var fields) || fields.Location.GetOffsetAndLength(text.Length) != (0, text.Length) ||
            !(text[fields.Label].SequenceEqual("PRIVATE KEY") || text[fields.Label].SequenceEqual("EC PRIVATE KEY")))
            throw new InvalidOperationException($"Set {SigningKey} to an unencrypted P-256 private key PEM.");
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            UpdateManifest.RequireP256(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static async Task<string?> ReadNotesAsync(string? path, CancellationToken token)
    {
        if (path is null) return null;
        await using var notes = File.OpenRead(path);
        var buffer = new byte[UpdateManifest.MaximumNotesLength * 4 + 4];
        var count = await notes.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (count == buffer.Length) throw new InvalidDataException("The update release notes are too large.");
        ReadOnlyMemory<byte> contents = buffer.AsMemory(0, count);
        if (contents.Span.StartsWith(Encoding.UTF8.Preamble)) contents = contents[Encoding.UTF8.Preamble.Length..];
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(contents.Span);
    }
}
