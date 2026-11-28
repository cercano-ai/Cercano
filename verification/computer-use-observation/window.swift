import AppKit
import Darwin

// No document loading, window enumeration, input injection or activation.
alarm(35) // Also terminates if the AppKit event loop stalls.
let app = NSApplication.shared
app.setActivationPolicy(.accessory)
let window = NSWindow(contentRect: NSRect(x: 80, y: 80, width: 360, height: 160),
                      styleMask: [.titled], backing: .buffered, defer: false)
window.title = "Disposable observation trial"
window.isReleasedWhenClosed = false
window.collectionBehavior = [.fullScreenNone]
let label = NSTextField(labelWithString: "CERCANO_SYNTHETIC_OBSERVATION_7F42")
label.frame = NSRect(x: 16, y: 60, width: 330, height: 40)
label.lineBreakMode = .byWordWrapping
label.maximumNumberOfLines = 2
window.contentView!.addSubview(label)
window.orderFrontRegardless()
DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) {
    print("\(getpid()) \(window.windowNumber)")
    fflush(stdout)
}
Timer.scheduledTimer(withTimeInterval: 34, repeats: false) { _ in
    window.close()
    app.terminate(nil)
}
app.run()
