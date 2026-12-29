namespace Sharpite;

/// <summary>Describes how macOS presents and activates a desktop application.</summary>
public enum MacActivationPolicy
{
    /// <summary>A regular application with a Dock icon, application menu and windows.</summary>
    Regular,

    /// <summary>An activatable application with windows but no Dock icon or application menu.</summary>
    Accessory,

    /// <summary>A background application that cannot create windows or activate.</summary>
    Prohibited
}

public sealed partial class SharpiteBuilder
{
    internal MacActivationPolicy? StartupMacActivationPolicy;

    /// <summary>Sets the macOS activation policy before starting the native host.</summary>
    /// <param name="policy">The initial activation policy. The default is Regular.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Prohibited starts without opening configured windows. Switch to an activatable policy before opening them.</remarks>
    public SharpiteBuilder UseMacActivationPolicy(MacActivationPolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        StartupMacActivationPolicy = policy;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private bool macActivationProhibited;

    private void CheckMacActivationPlatform()
    {
        if (!OperatingSystem.IsMacOS() || Backend != WebViewBackend.System)
            throw new PlatformNotSupportedException("Activation policy requires the macOS system webview host.");
    }

    /// <summary>Reads the current AppKit activation policy of this running application.</summary>
    public Task<MacActivationPolicy> GetMacActivationPolicyAsync()
    {
        CheckMacActivationPlatform();
        return OnUiAsync(() =>
        {
            try
            {
                var policy = (MacActivationPolicy)Native.sp_mac_get_activation_policy();
                return Enum.IsDefined(policy) ? policy : throw new InvalidOperationException("The macOS activation policy could not be read.");
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new PlatformNotSupportedException("The native adapter does not support macOS activation policy.", ex);
            }
        });
    }

    /// <summary>Attempts to change the running macOS application's activation policy.</summary>
    /// <param name="policy">The requested activation policy.</param>
    /// <returns>Whether AppKit applied the requested policy.</returns>
    /// <remarks>Close open Sharpite windows before switching to Prohibited. No windows are closed by this method.</remarks>
    public Task<bool> SetMacActivationPolicyAsync(MacActivationPolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        CheckMacActivationPlatform();
        return OnUiAsync(() =>
        {
            try
            {
                if (Native.sp_mac_set_activation_policy((int)policy) == 0) return false;
                macActivationProhibited = policy == MacActivationPolicy.Prohibited;
                return true;
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new PlatformNotSupportedException("The native adapter does not support macOS activation policy.", ex);
            }
        });
    }
}
