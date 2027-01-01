// PilotTarget is a disposable AppKit window for piloting computer use.
//
// It is the ONLY surface pilot actions are meant to touch. Every state change
// (button presses, text edits) is written to a JSON file so an action's effect
// can be verified independently of what the driver reports.
//
// Usage: PilotTarget <state.json>
import AppKit

final class Controller: NSObject, NSApplicationDelegate, NSTextFieldDelegate {
    let statePath: String
    var window: NSWindow!
    let countLabel = NSTextField(labelWithString: "Presses: 0")
    let field = NSTextField(string: "")
    var presses = 0

    init(statePath: String) { self.statePath = statePath }

    func applicationDidFinishLaunching(_ note: Notification) {
        window = NSWindow(contentRect: NSRect(x: 200, y: 200, width: 420, height: 220),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable],
                          backing: .buffered, defer: false)
        window.title = "Cercano Pilot Target"

        // A real menu bar so menu invocation and shortcuts can be piloted.
        let mainMenu = NSMenu()
        let appItem = NSMenuItem(); mainMenu.addItem(appItem)
        let appMenu = NSMenu(); appMenu.addItem(withTitle: "Quit PilotTarget", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appItem.submenu = appMenu
        let actionsItem = NSMenuItem(); mainMenu.addItem(actionsItem)
        let actions = NSMenu(title: "Actions")
        let reset = NSMenuItem(title: "Reset", action: #selector(resetState), keyEquivalent: "r")
        reset.target = self
        actions.addItem(reset)
        actionsItem.submenu = actions
        NSApp.mainMenu = mainMenu

        let button = NSButton(title: "Press me", target: self, action: #selector(press))
        button.setAccessibilityIdentifier("pilot.press")
        field.placeholderString = "Type here"
        field.delegate = self
        field.setAccessibilityIdentifier("pilot.text")
        countLabel.setAccessibilityIdentifier("pilot.count")

        let stack = NSStackView(views: [countLabel, button, field])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 14
        stack.edgeInsets = NSEdgeInsets(top: 24, left: 24, bottom: 24, right: 24)
        field.widthAnchor.constraint(equalToConstant: 360).isActive = true
        window.contentView = stack
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        writeState()
    }

    @objc func press() {
        presses += 1
        countLabel.stringValue = "Presses: \(presses)"
        writeState()
    }

    @objc func resetState() {
        presses = 0
        countLabel.stringValue = "Presses: 0"
        field.stringValue = ""
        writeState()
    }

    func controlTextDidChange(_ note: Notification) { writeState() }

    func writeState() {
        let state: [String: Any] = [
            "pid": ProcessInfo.processInfo.processIdentifier,
            "window_number": window.windowNumber,
            "presses": presses,
            "text": field.stringValue,
            "updated": ISO8601DateFormatter().string(from: Date()),
        ]
        if let data = try? JSONSerialization.data(withJSONObject: state, options: [.prettyPrinted, .sortedKeys]) {
            try? data.write(to: URL(fileURLWithPath: statePath), options: .atomic)
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ app: NSApplication) -> Bool { true }
}

let args = CommandLine.arguments
guard args.count == 2 else {
    FileHandle.standardError.write("usage: PilotTarget <state.json>\n".data(using: .utf8)!)
    exit(2)
}
let app = NSApplication.shared
app.setActivationPolicy(.regular)
let controller = Controller(statePath: args[1])
app.delegate = controller
app.run()
