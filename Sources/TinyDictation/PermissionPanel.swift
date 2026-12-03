import AppKit
import Combine
import SwiftUI

@MainActor
final class PermissionPanel: NSObject, NSWindowDelegate {
    private enum Presentation { case closed, onboarding, guidance }

    private struct PanelContent {
        let window: NSPanel
        let hosting: NSHostingController<PermissionsView>
        let width: CGFloat
    }

    private let state: DictationPermissions
    private var presentation = Presentation.closed
    private var onboarding: PanelContent?
    private var guidance: PanelContent?
    private var settingsPlacement: DispatchWorkItem?
    private var stateChanges: AnyCancellable?
    private static let settingsBundleID = "com.apple.systempreferences"
    private static let finderBundleID = "com.apple.finder"
    private static let screenMargin: CGFloat = 14

    init(state: DictationPermissions) {
        self.state = state
        super.init()
        let notifications = NSWorkspace.shared.notificationCenter
        notifications.addObserver(self, selector: #selector(activeApplicationChanged),
                                  name: NSWorkspace.didActivateApplicationNotification, object: nil)
        notifications.addObserver(self, selector: #selector(applicationTerminated(_:)),
                                  name: NSWorkspace.didTerminateApplicationNotification, object: nil)
        stateChanges = state.objectWillChange.sink { [weak self] _ in
            DispatchQueue.main.async { self?.resizeVisiblePanel() }
        }
    }

    deinit { NSWorkspace.shared.notificationCenter.removeObserver(self) }

    func show() {
        let screen = guidance?.window.screen ?? onboarding?.window.screen ?? currentScreen
        clearPlacement()
        guidance?.window.orderOut(nil)
        presentation = .onboarding
        if onboarding == nil { onboarding = makePanel(compact: false) }
        guard let onboarding else { return }
        resize(onboarding, on: screen, recenter: !onboarding.window.isVisible)
        if NSApp.isHidden { NSApp.unhide(nil) }
        NSApp.activate(ignoringOtherApps: true)
        onboarding.window.makeKeyAndOrderFront(nil)
    }

    func guideNextToSettings() {
        let screen = onboarding?.window.screen ?? currentScreen
        clearPlacement()
        onboarding?.window.orderOut(nil)
        presentation = .guidance
        if guidance == nil { guidance = makePanel(compact: true) }
        placeGuide(on: screen)
        updateGuidanceVisibility()

        // Settings may open or move to the requested pane after the deep link returns.
        let placement = DispatchWorkItem { [weak self] in
            guard let self, self.presentation == .guidance else { return }
            self.placeGuide(on: screen)
            self.settingsPlacement = nil
        }
        settingsPlacement = placement
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.6, execute: placement)
    }

    func close() {
        clearPlacement()
        presentation = .closed
        guidance?.window.orderOut(nil)
        onboarding?.window.orderOut(nil)
    }

    func finishGuidance() {
        guard presentation == .guidance else { return }
        let screen = guidance?.window.screen ?? currentScreen
        clearPlacement()
        guidance?.window.orderOut(nil)
        presentation = .onboarding
        if onboarding == nil { onboarding = makePanel(compact: false) }
        guard let onboarding else { return }
        resize(onboarding, on: screen, recenter: true)
        onboarding.window.orderFront(nil)
    }

    func windowWillClose(_ notification: Notification) {
        guard let window = notification.object as? NSWindow,
              (presentation == .onboarding && window === onboarding?.window)
                || (presentation == .guidance && window === guidance?.window) else { return }
        clearPlacement()
        presentation = .closed
    }

    func windowWillMove(_ notification: Notification) {
        guard let window = notification.object as? NSWindow, window === guidance?.window,
              let event = NSApp.currentEvent,
              event.type == .leftMouseDown || event.type == .leftMouseDragged else { return }
        clearPlacement()
    }

    private func makePanel(compact: Bool) -> PanelContent {
        let width: CGFloat = compact ? 368 : 480
        let contentRect = NSRect(x: 0, y: 0, width: width, height: compact ? 305 : 365)
        var style: NSWindow.StyleMask = [.titled, .closable]
        if compact { style.insert(.nonactivatingPanel) }
        let panel = NSPanel(contentRect: contentRect, styleMask: style, backing: .buffered, defer: false)
        panel.title = compact ? "Fari" : "Разрешения Fari"
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.isFloatingPanel = compact
        panel.level = compact ? .floating : .normal
        panel.becomesKeyOnlyIfNeeded = false
        if compact {
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        }
        panel.delegate = self
        let hosting = NSHostingController(rootView: PermissionsView(state: state, compact: compact))
        hosting.sizingOptions = []
        panel.contentViewController = hosting
        return PanelContent(window: panel, hosting: hosting, width: width)
    }

    private var currentScreen: NSScreen? {
        let cursor = NSEvent.mouseLocation
        return NSScreen.screens.first { $0.frame.contains(cursor) } ?? NSScreen.main
    }

    private func resizeVisiblePanel() {
        switch presentation {
        case .closed:
            break
        case .onboarding:
            if let onboarding { resize(onboarding, on: onboarding.window.screen ?? currentScreen) }
        case .guidance:
            if let guidance { resize(guidance, on: guidance.window.screen ?? currentScreen) }
        }
    }

    private func resize(_ panel: PanelContent, on screen: NSScreen?, recenter: Bool = false) {
        guard let screen else { return }
        let visible = screen.visibleFrame.insetBy(dx: Self.screenMargin, dy: Self.screenMargin)
        let frame = panel.window.frame
        let oldContent = panel.window.contentRect(forFrameRect: frame)
        let titleHeight = frame.height - oldContent.height
        let width = min(panel.width, visible.width)
        let availableHeight = max(1, visible.height - titleHeight)
        let size = panel.hosting.sizeThatFits(in: NSSize(width: width, height: availableHeight))
        let height = min(availableHeight, ceil(size.height)) + titleHeight
        guard height > titleHeight, height.isFinite else { return }
        let origin = recenter ? NSPoint(x: visible.midX - width / 2, y: visible.midY - height / 2)
            : NSPoint(x: frame.minX, y: frame.maxY - height)
        setFrame(NSRect(origin: origin, size: NSSize(width: width, height: height)), for: panel.window, inside: visible)
    }

    private func placeGuide(on preferredScreen: NSScreen?) {
        guard let guidance else { return }
        let settings = settingsFrame()
        let screen = settings.flatMap { frame in NSScreen.screens.first { $0.frame.contains(NSPoint(x: frame.midX, y: frame.midY)) } }
            ?? preferredScreen ?? currentScreen
        guard let screen else { return }
        resize(guidance, on: screen)
        let visible = screen.visibleFrame.insetBy(dx: Self.screenMargin, dy: Self.screenMargin)
        let size = guidance.window.frame.size
        let gap = Self.screenMargin
        var origin = NSPoint(x: visible.minX, y: visible.minY)
        if let settings {
            let y = settings.maxY - size.height - gap
            if settings.minX - gap - size.width >= visible.minX {
                origin = NSPoint(x: settings.minX - gap - size.width, y: y)
            } else if settings.maxX + gap + size.width <= visible.maxX {
                origin = NSPoint(x: settings.maxX + gap, y: y)
            } else if settings.minY - gap - size.height >= visible.minY {
                origin.y = settings.minY - gap - size.height
            } else if settings.maxY + gap + size.height <= visible.maxY {
                origin.y = settings.maxY + gap
            }
        }
        setFrame(NSRect(origin: origin, size: size), for: guidance.window, inside: visible)
    }

    private func setFrame(_ frame: NSRect, for panel: NSPanel, inside visible: NSRect) {
        var frame = frame
        frame.origin.x = max(visible.minX, min(frame.minX, visible.maxX - frame.width))
        frame.origin.y = max(visible.minY, min(frame.minY, visible.maxY - frame.height))
        if panel.frame != frame { panel.setFrame(frame, display: panel.isVisible) }
    }

    private func settingsFrame() -> NSRect? {
        guard let pid = NSRunningApplication.runningApplications(withBundleIdentifier: Self.settingsBundleID).first?.processIdentifier,
              let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID) as? [[String: Any]],
              let mainScreen = NSScreen.screens.first else { return nil }
        for window in windows {
            // Position from System Settings' geometry only, without AX or screen recording permission.
            guard window[kCGWindowOwnerPID as String] as? pid_t == pid,
                  window[kCGWindowLayer as String] as? Int == 0,
                  let bounds = window[kCGWindowBounds as String] as? NSDictionary,
                  let rect = CGRect(dictionaryRepresentation: bounds), rect.width >= 300, rect.height >= 240 else { continue }
            return NSRect(x: rect.minX, y: mainScreen.frame.maxY - rect.maxY, width: rect.width, height: rect.height)
        }
        return nil
    }

    @objc private func activeApplicationChanged() { updateGuidanceVisibility() }

    @objc private func applicationTerminated(_ notification: Notification) {
        let app = notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
        if app?.bundleIdentifier == Self.settingsBundleID { finishGuidance() }
    }

    private func updateGuidanceVisibility() {
        guard presentation == .guidance, let panel = guidance?.window else { return }
        let app = NSWorkspace.shared.frontmostApplication
        if app?.processIdentifier == ProcessInfo.processInfo.processIdentifier
            || app?.bundleIdentifier == Self.settingsBundleID || app?.bundleIdentifier == Self.finderBundleID {
            if !panel.isVisible { panel.orderFrontRegardless() }
        } else {
            panel.orderOut(nil)
        }
    }

    private func clearPlacement() {
        settingsPlacement?.cancel()
        settingsPlacement = nil
    }
}
