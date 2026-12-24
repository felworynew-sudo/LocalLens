import AppKit
import Carbon
import CoreGraphics

private let hotID = EventHotKeyID(signature: 0x4c4c454e, id: 1)

final class LensApplication: NSObject, NSApplicationDelegate {
    private let overlay = LensOverlay()
    private let engine = MacEngine()
    private var item: NSStatusItem!
    private var toggleItem: NSMenuItem!
    private var message: NSMenuItem!
    private var hotKey: EventHotKeyRef?
    private var handler: EventHandlerRef?
    private var timer: Timer?
    private var active = false
    private var closing = false
    private var capture: LensCapture?
    private var target: FocusWindow?
    private var waitingFor: CGWindowID?
    private var bindAfter: TimeInterval = 0
    private var lastPoll: TimeInterval = -1
    private var fastUntil: TimeInterval = -1
    private var blinkOnShow = false
    private var visible = false
    private var observer: NSObjectProtocol?

    func applicationDidFinishLaunching(_ notification: Notification) {
        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if CommandLine.arguments.contains("--test-session") { item.isVisible = false }
        item.button?.image = NSImage(systemSymbolName:"character.bubble",accessibilityDescription:"LocalLens")
        if item.button?.image == nil { item.button?.title = "LL" }
        let menu = NSMenu()
        menu.addItem(withTitle:"LocalLens    EN → RU",action:nil,keyEquivalent:"")
        message = menu.addItem(withTitle:"Локальный перевод выключен",action:nil,keyEquivalent:"")
        menu.addItem(.separator())
        toggleItem = menu.addItem(withTitle:"Включить перевод",action:#selector(toggle),keyEquivalent:"")
        toggleItem.target = self
        let permission = menu.addItem(withTitle:"Доступ к записи экрана…",action:#selector(explainAccess),keyEquivalent:"")
        permission.target = self
        menu.addItem(.separator())
        menu.addItem(withTitle:"Завершить LocalLens",action:#selector(NSApplication.terminate(_:)),keyEquivalent:"q").target = NSApp
        item.menu = menu
        registerShortcut()
        observer = NSWorkspace.shared.notificationCenter.addObserver(forName:NSWorkspace.didActivateApplicationNotification,
            object:nil,queue:.main) { [weak self] _ in
            guard let self = self,self.active else { return }
            self.lastPoll = -1
            self.poll()
        }
        refresh()
        if CommandLine.arguments.contains("--test-session") {
            let valid = item.menu?.numberOfItems == 7 && toggleItem.target === self && !active && capture == nil
            print((valid ? "OK " : "FAIL ") + "menu initialized and capture off at launch")
            print((hotKey != nil ? "OK " : "UNAVAILABLE ") + "Control+Option+Shift+T")
            print("Screen recording preflight=\(CGPreflightScreenCaptureAccess())")
            fflush(stdout)
            DispatchQueue.main.async { NSApp.terminate(nil) }
        }
    }

    private func registerShortcut() {
        var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let result = InstallEventHandler(GetApplicationEventTarget(), { _, event, context -> OSStatus in
            guard let event = event, let context = context else { return OSStatus(eventNotHandledErr) }
            var identifier = EventHotKeyID()
            let status = GetEventParameter(event,EventParamName(kEventParamDirectObject),
                EventParamType(typeEventHotKeyID),nil,numericCast(MemoryLayout<EventHotKeyID>.size),nil,&identifier)
            guard status == noErr, identifier.signature == hotID.signature, identifier.id == hotID.id else {
                return OSStatus(eventNotHandledErr)
            }
            let app = Unmanaged<LensApplication>.fromOpaque(context).takeUnretainedValue()
            DispatchQueue.main.async { app.toggle() }
            return noErr
        },1,&type,Unmanaged.passUnretained(self).toOpaque(),&handler)
        guard result == noErr else { return }
        let modifiers = UInt32(controlKey | optionKey | shiftKey)
        if RegisterEventHotKey(UInt32(kVK_ANSI_T),modifiers,hotID,GetApplicationEventTarget(),0,&hotKey) != noErr {
            hotKey = nil
        }
    }

    private func refresh(_ note: String? = nil) {
        let shortcut = hotKey == nil ? "" : "    ⌃⌥⇧T"
        toggleItem.title = (active ? "Выключить перевод" : "Включить перевод") + shortcut
        message.title = note ?? (hotKey == nil ? "Сочетание занято. Используйте меню." :
            (active ? "Перевод на этом Mac" : "Локальный перевод выключен"))
        item.button?.toolTip = "LocalLens  ·  " + message.title
        item.button?.contentTintColor = active ? .systemBlue : nil
    }

    @objc private func explainAccess() {
        let granted = CGPreflightScreenCaptureAccess()
        let alert = NSAlert()
        alert.messageText = granted ? "Доступ к записи экрана разрешён" : "LocalLens нужен доступ к записи экрана"
        alert.informativeText = granted ?
          "Откройте нужное окно и нажмите Control + Option + Shift + T. Английский текст переводится на русский локально." :
          "Разрешите запись экрана для LocalLens в системных настройках конфиденциальности. Затем при необходимости закройте и заново откройте приложение. Кадры обрабатываются на этом Mac."
        alert.addButton(withTitle:granted ? "ОК" : "Запросить доступ")
        if !granted { alert.addButton(withTitle:"Отмена") }
        NSApp.activate(ignoringOtherApps:true)
        if alert.runModal() == .alertFirstButtonReturn && !granted {
            if !CGRequestScreenCaptureAccess(),
               let url = URL(string:"x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture") {
                NSWorkspace.shared.open(url)
            }
        }
    }

    @objc func toggle() {
        if closing { return }
        if active {
            active = false
            timer?.invalidate();timer = nil
            capture?.stop();capture = nil
            target = nil
            waitingFor = nil
            refresh()
            if visible {
                closing = true
                overlay.blink()
                DispatchQueue.main.asyncAfter(deadline:.now()+0.37) { [weak self] in
                    self?.releaseWindow()
                    self?.closing = false
                }
            } else { releaseWindow() }
            return
        }
        guard CGPreflightScreenCaptureAccess() else {
            refresh("Нужен доступ к записи экрана")
            explainAccess()
            return
        }
        active = true
        blinkOnShow = true
        lastPoll = -1
        refresh("Поиск окна…")
        let pulse = Timer(timeInterval:1/60.0,repeats:true) { [weak self] _ in self?.poll() }
        pulse.tolerance = 0.003
        RunLoop.main.add(pulse,forMode:.common)
        timer = pulse
        poll()
    }

    private func releaseWindow() {
        capture?.stop();capture = nil
        target = nil
        visible = false
        overlay.hide()
    }

    private func poll() {
        guard active else { return }
        let now = ProcessInfo.processInfo.systemUptime
        let dragging = NSEvent.pressedMouseButtons & 1 != 0
        if !dragging && now > fastUntil && lastPoll >= 0 && now-lastPoll < 0.090 { return }
        lastPoll = now
        guard let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier,
              pid != ProcessInfo.processInfo.processIdentifier,
              let window = FocusWindow.find(pid) else {
            if target != nil { releaseWindow();refresh("Ожидание окна…") }
            waitingFor = nil
            return
        }
        if let old = target, old.pid == window.pid, old.id == window.id, old.frame.size == window.frame.size {
            if window.frame.origin != old.frame.origin {
                fastUntil = now+0.25
                target = window
                if visible { overlay.move(window.frame) }
            }
            return
        }
        if target != nil {
            releaseWindow()
            bindAfter = now+0.095
            waitingFor = window.id
        }
        if waitingFor == window.id && now < bindAfter { return }
        waitingFor = nil
        target = window
        let source = LensCapture(engine:engine)
        capture = source
        source.ready = { [weak self,weak source] size in
            guard let self = self,let source = source,self.capture === source,let current = self.target,
                  NSWorkspace.shared.frontmostApplication?.processIdentifier == current.pid else { return }
            self.overlay.show(current.frame,pixels:size)
            self.visible = true
            if self.blinkOnShow { self.overlay.blink();self.blinkOnShow = false }
            self.refresh()
        }
        source.paint = { [weak self,weak source] lines in
            guard let self = self,let source = source,self.capture === source,self.visible,
                  NSWorkspace.shared.frontmostApplication?.processIdentifier == self.target?.pid else { return }
            self.overlay.present(lines)
        }
        source.failed = { [weak self,weak source] problem in
            guard let self = self,let source = source,self.capture === source else { return }
            self.releaseWindow()
            self.refresh(problem)
            self.waitingFor = window.id
            self.bindAfter = ProcessInfo.processInfo.systemUptime+2
        }
        source.begin(window)
    }

    func applicationWillTerminate(_ notification: Notification) {
        timer?.invalidate()
        releaseWindow()
        if let observer = observer { NSWorkspace.shared.notificationCenter.removeObserver(observer) }
        if let hotKey = hotKey { UnregisterEventHotKey(hotKey) }
        if let handler = handler { RemoveEventHandler(handler) }
        engine.shutdown()
    }
}

if CommandLine.arguments.contains("--self-test") {
    exit(LensChecks.run() ? 0 : 1)
}
let app = NSApplication.shared
if CommandLine.arguments.contains("--test-pipeline") {
    app.setActivationPolicy(.prohibited)
    let standard = LensChecks.pipeline(scale:1)
    let retina = LensChecks.pipeline(scale:2)
    let ok = standard && retina
    print((ok ? "OK " : "FAIL ") + "Vision, translation, layout, scrolling, pinned header and scene change")
    exit(ok ? 0 : 1)
}
if CommandLine.arguments.contains("--test-layers") {
    app.setActivationPolicy(.prohibited)
    let passed = LensOverlay().testLayers()
    print((passed ? "OK " : "FAIL ") + "hidden overlay, pending text, native glyphs, retained motion and cleanup")
    exit(passed ? 0 : 1)
}
if let identifier = Bundle.main.bundleIdentifier,
   NSRunningApplication.runningApplications(withBundleIdentifier:identifier)
    .contains(where:{ $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }) { exit(0) }
let delegate = LensApplication()
app.setActivationPolicy(.accessory)
app.delegate = delegate
app.run()
