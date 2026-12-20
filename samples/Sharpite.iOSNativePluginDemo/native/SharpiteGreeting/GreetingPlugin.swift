import Foundation

@objc(SPGreetingPluginDelegate)
public protocol SPGreetingPluginDelegate: NSObjectProtocol {
    @objc(greetingPlugin:didProduceMessage:)
    func greetingPlugin(_ plugin: SPGreetingPlugin, didProduceMessage message: String)
}

@objc(SPGreetingPlugin)
public final class SPGreetingPlugin: NSObject {
    @objc public weak var delegate: SPGreetingPluginDelegate?

    @objc public override init() {
        super.init()
    }

    @objc(greet:)
    public func greet(_ name: String) -> String {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            self.delegate?.greetingPlugin(self, didProduceMessage: "Swift delegate: \(name)")
        }
        return "Swift says hello, \(name)!"
    }
}
