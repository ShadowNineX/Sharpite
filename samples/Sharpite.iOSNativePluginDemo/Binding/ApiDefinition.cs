using Foundation;
using ObjCRuntime;

namespace Sharpite.iOSNativePluginDemo.Binding;

[Protocol, Model]
[BaseType(typeof(NSObject))]
interface SPGreetingPluginDelegate
{
    [Abstract]
    [Export("greetingPlugin:didProduceMessage:")]
    void DidProduceMessage(SPGreetingPlugin plugin, string message);
}

[BaseType(typeof(NSObject))]
interface SPGreetingPlugin
{
    [NullAllowed]
    [Export("delegate", ArgumentSemantic.Weak)]
    NSObject WeakDelegate { get; set; }

    [Export("greet:")]
    string Greet(string name);
}
