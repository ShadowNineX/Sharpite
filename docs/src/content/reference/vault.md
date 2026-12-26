# Password-protected vault clients

`SecretVault` stores encrypted snapshots in an app-controlled directory. Its optional named clients keep their readable values and protected signing keys separate from the vault's existing `Get` and `Set` namespace. Choose a strong password through a trusted channel, keep the parent directory private, and clear password and returned secret byte arrays when finished.

```csharp
using var vault = SecretVault.Open(snapshotPath, passwordBytes);
var client = vault.CreateClient("account");
client.Set("token", tokenBytes);
client.GenerateSigningKey("device");
byte[] publicKey = client.GetSigningPublicKey("device");
byte[] signature = client.Sign("device", messageBytes);
vault.Save();
```

Use `SecretVault.Create` for a new snapshot and `OpenClient` for a previously saved client. Client values are readable only through that client's `Get`; the caller owns the returned copy. `Remove` removes a client value, and `RemoveSigningKey` removes a key. Call `Save` to persist changes. Locking or disposing discards unsaved changes and makes existing client handles unusable.

Signing uses P-256 ECDSA with SHA-256. Public keys use SubjectPublicKeyInfo encoding and signatures use fixed-width IEEE P1363 encoding. Private key bytes are not returned by the client or the original vault `Get` API. They are held in the unlocked process and encrypted in the snapshot; this is not hardware-backed protection against a compromised process. Keep these APIs in trusted managed code and expose only operations your frontend needs.

Snapshots without clients continue to use the original `SPVAULT1` format. Saving after creating a client writes `SPVAULT2`, which preserves all existing values in a separate namespace. This version of Sharpite can read both formats. Older versions reject the new format, so keep a secure backup before upgrading and do not expect an older app to open a saved client snapshot. An unsaved client does not change the existing snapshot.

This is not wire-compatible with [Tauri Stronghold](https://v2.tauri.app/reference/javascript/stronghold/). It provides named clients and backend-only protected P-256 signing, not Stronghold's Ed25519, BIP39 or SLIP10 procedures, snapshot format or frontend API.
