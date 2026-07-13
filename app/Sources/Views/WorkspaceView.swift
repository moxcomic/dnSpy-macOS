import SwiftUI
import UniformTypeIdentifiers

struct WorkspaceView: View {
    @EnvironmentObject var engine: EngineClient
    @StateObject private var store: TreeStore
    @State private var selection: String?
    @StateObject private var code = CodeDocument(engine: EngineClient.shared)
    @StateObject private var history = NavigationHistory()
    @StateObject private var search = SearchStore(engine: EngineClient.shared)
    @StateObject private var analyzer = AnalyzerStore(engine: EngineClient.shared)
    @StateObject private var inspector = InspectorStore(engine: EngineClient.shared)
    @StateObject private var debug = DebugStore(engine: EngineClient.shared)
    @StateObject private var breakpoints = BreakpointStore(engine: EngineClient.shared)
    @StateObject private var variables = VariablesStore(engine: EngineClient.shared)
    @StateObject private var mcp = MCPStore(engine: EngineClient.shared)
    @State private var showMCP = false
    @State private var drawerMode = "analyzer"
    @State private var debugPresented = false
    @State private var breakpointsPresented = false
    @State private var variablesPresented = false
    @State private var showQuickOpen = false
    @State private var navigatorMode = "explorer"
    @State private var resizeStartHeight: CGFloat?

    init() { _store = StateObject(wrappedValue: TreeStore(engine: EngineClient.shared)) }

    var body: some View {
        VStack(spacing: 0) {
            splitView
            bottomDrawer
        }
        .background { navigationShortcuts }
        .overlay { quickOpenOverlay }
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                Button { showMCP.toggle() } label: {
                    Label("MCP", systemImage: mcpRunning ? "network.badge.shield.half.filled" : "network")
                }
                .popover(isPresented: $showMCP, arrowEdge: .bottom) { MCPPanel(store: mcp) }
            }
        }
        // Start the engine, then attach the debug/breakpoint subscription (needs conn connected first).
        // Wired here (not in BreakpointsPanel) because it drives the always-visible gutter marker, so it
        // must stay active regardless of which bottom drawer is open.
        .task { await engine.start(); await breakpoints.subscribe(); await mcp.refresh() }
        .onChange(of: engine.assemblies) { _, a in store.setRoots(a) }
        .onChange(of: selection) { _, id in
            if let id { history.visit(id) }
            inspector.load(id)
            Task { await code.show(nodeId: isDecompilable(id) ? id : nil) }
        }
        // Drawer-dismissal glue: closing the segment you're viewing falls back to another still-open one.
        // Guarded by `drawerMode ==` so closing a background segment never yanks the visible one away.
        .onChange(of: analyzer.isPresented) { _, on in
            if !on && drawerMode == "analyzer" {
                if debugPresented { drawerMode = "debug" } else if breakpointsPresented { drawerMode = "breakpoints" } else if variablesPresented { drawerMode = "variables" }
            }
        }
        .onChange(of: debugPresented) { _, on in
            if !on && drawerMode == "debug" {
                if analyzer.isPresented { drawerMode = "analyzer" } else if breakpointsPresented { drawerMode = "breakpoints" } else if variablesPresented { drawerMode = "variables" }
            }
        }
        .onChange(of: breakpointsPresented) { _, on in
            if !on && drawerMode == "breakpoints" {
                if analyzer.isPresented { drawerMode = "analyzer" } else if debugPresented { drawerMode = "debug" } else if variablesPresented { drawerMode = "variables" }
            }
        }
        .onChange(of: variablesPresented) { _, on in
            if !on && drawerMode == "variables" {
                if analyzer.isPresented { drawerMode = "analyzer" } else if debugPresented { drawerMode = "debug" } else if breakpointsPresented { drawerMode = "breakpoints" }
            }
        }
        .onChange(of: debug.currentExecution) { _, exec in
            if let exec { selection = exec.nodeId }   // jump to the stopped method; highlight follows via highlightLine
        }
        // Variables refresh rides debug.state transitions. This relies on the real engine emitting
        // paused -> running -> paused on a step (MonoDebugSession publishes Running before the pump's Paused,
        // which also breaks SetState's same-state dedup) so onChange reliably fires clear() then refresh().
        // (The fake session emits paused -> paused with no Running interlude; that path is test-only.)
        .onChange(of: debug.state) { _, s in
            if s == .paused { Task { await variables.refresh(threadId: debug.pausedThreadId ?? 1) } }
            else { variables.clear() }
        }
        .onDrop(of: [.fileURL], isTargeted: nil) { providers in
            loadDropped(providers); return true
        }
    }

    private var splitView: some View {
        NavigationSplitView {
            navigatorPane
        } content: {
            codePane
        } detail: {
            InspectorView(store: inspector, onNavigate: { id in selection = id })
        }
    }

    @ViewBuilder private var bottomDrawer: some View {
        if analyzer.isPresented || debugPresented || breakpointsPresented || variablesPresented {
            Divider()
                .frame(height: 3).contentShape(Rectangle())
                .gesture(
                    DragGesture()
                        .onChanged { v in
                            let start = resizeStartHeight ?? analyzer.panelHeight
                            resizeStartHeight = start
                            analyzer.panelHeight = min(480, max(120, start - v.translation.height))
                        }
                        .onEnded { _ in resizeStartHeight = nil }
                )
            VStack(spacing: 0) {
                Picker("", selection: $drawerMode) { Text("Analyzer").tag("analyzer"); Text("Debug").tag("debug"); Text("Breakpoints").tag("breakpoints"); Text("Variables").tag("variables") }
                    .pickerStyle(.segmented).frame(width: 380).padding(.vertical, 4)
                if drawerMode == "debug" {
                    DebugPanel(store: debug, onNavigate: { id in selection = id },
                               onClose: { debugPresented = false },
                               onSelectFrame: { frame in if let id = frame.nodeId { debug.currentExecution = ExecutionLocation(nodeId: id, line: frame.line) } },
                               launchTargets: engine.assemblies)
                } else if drawerMode == "breakpoints" {
                    BreakpointsPanel(store: breakpoints,
                                     onNavigate: { id, _ in selection = id },   // navigate only — no exec highlight for a breakpoint jump
                                     onClose: { breakpointsPresented = false })
                } else if drawerMode == "variables" {
                    VariablesPanel(store: variables, onClose: { variablesPresented = false })
                } else {
                    AnalyzerPanel(store: analyzer, onNavigate: { id in selection = id })
                }
            }
            .frame(height: analyzer.panelHeight)
        }
    }

    @ViewBuilder private var quickOpenOverlay: some View {
        if showQuickOpen {
            Color.black.opacity(0.15).ignoresSafeArea().onTapGesture { showQuickOpen = false }
            QuickOpenView(store: search,
                          onPick: { id in selection = id },
                          onClose: { showQuickOpen = false })
        }
    }

    @ViewBuilder private var navigatorPane: some View {
        VStack(spacing: 6) {
            Picker("", selection: $navigatorMode) { Text("Explorer").tag("explorer"); Text("Search").tag("search") }
                .pickerStyle(.segmented).padding(.horizontal, 8).padding(.top, 6)
            if navigatorMode == "explorer" {
                AssemblyTreeView(store: store, selection: $selection,
                                 onAnalyze: { node in drawerMode = "analyzer"; analyzer.analyze(nodeId: node.id, label: node.label, kind: node.kind) })
                    .overlay { if store.roots.isEmpty { dropHint } }
            } else {
                SearchSidebarView(store: search, selection: $selection)
            }
        }
        .navigationSplitViewColumnWidth(min: 220, ideal: 280)
    }

    // MARK: - Breakpoint / execution wiring (M2b-2)

    /// The decompiled type currently shown (first "type:" member); gutter clicks + list rows key off this.
    private var currentTypeNodeId: String? { code.result?.members.first { $0.id.hasPrefix("type:") }?.id }
    /// Gutter markers + the exec-line highlight are C#-only (IL line coordinates differ).
    private var isCSharp: Bool { code.language == "csharp" }

    /// Gutter marker state keyed by resolved line: true = bound & enabled (solid), false = unbound/disabled.
    private var gutterLines: [Int: Bool] {
        guard let t = currentTypeNodeId else { return [:] }
        return Dictionary(breakpoints.breakpoints(forType: t).map { ($0.resolvedLine, $0.bound && $0.enabled) },
                          uniquingKeysWith: { a, _ in a })
    }
    /// The line to highlight for the current pause — only when the stop is in the shown type AND mapped.
    /// FrameInfo.line == -1 means unmapped: still auto-navigate (via the currentExecution onChange), no line highlight.
    private var highlightLine: Int? {
        guard let exec = debug.currentExecution,
              code.result?.members.contains(where: { $0.id == exec.nodeId }) == true,
              exec.line >= 0 else { return nil }
        return exec.line
    }

    @ViewBuilder private var codePane: some View {
        Group {
            if let sel = selection, sel.hasPrefix("res:") {
                ResourceView(nodeId: sel)
            } else if code.text.isEmpty {
                ContentUnavailableView("Select a type", systemImage: "curlybraces")
            } else {
                CodeTextView(result: code.result, scrollToLine: highlightLine ?? code.scrollTarget,
                             onNavigate: { id in selection = id },
                             typeNodeId: isCSharp ? currentTypeNodeId : nil,
                             breakpointLines: isCSharp ? gutterLines : [:],
                             onToggleBreakpoint: { line in
                                 guard isCSharp, let t = currentTypeNodeId else { return }   // gutter is C#-only
                                 Task { await breakpoints.toggle(typeNodeId: t, line: line) }
                             },
                             highlightLine: isCSharp ? highlightLine : nil)
            }
        }
        .navigationSplitViewColumnWidth(min: 400, ideal: 640)
        .overlay(alignment: .top) { if code.loading && !(selection?.hasPrefix("res:") ?? false) { ProgressView().controlSize(.small).padding(6) } }
        .overlay(alignment: .topTrailing) { if !(selection?.hasPrefix("res:") ?? false) { languagePicker } }
    }

    private var languagePicker: some View {
        Picker("", selection: Binding(get: { code.language },
                                      set: { new in Task { await code.setLanguage(new) } })) {
            Text("C#").tag("csharp"); Text("IL").tag("il")
        }
        .pickerStyle(.segmented).frame(width: 96).padding(8)
    }

    @ViewBuilder private var navigationShortcuts: some View {
        Button("") { if let id = history.goBack() { selection = id } }
            .keyboardShortcut("[", modifiers: .command).hidden().disabled(!history.canBack)
        Button("") { if let id = history.goForward() { selection = id } }
            .keyboardShortcut("]", modifiers: .command).hidden().disabled(!history.canForward)
        Button("") { showQuickOpen.toggle() }
            .keyboardShortcut("o", modifiers: [.command, .shift]).hidden()
        Button("") { navigatorMode = "search" }
            .keyboardShortcut("f", modifiers: [.command, .shift]).hidden()
        Button("") { analyzeSelection() }
            .keyboardShortcut("a", modifiers: [.command, .option]).hidden()
        Button("") { debugPresented.toggle(); if debugPresented { drawerMode = "debug" } }
            .keyboardShortcut("d", modifiers: [.command, .option]).hidden()
        Button("") { breakpointsPresented.toggle(); if breakpointsPresented { drawerMode = "breakpoints" } }
            .keyboardShortcut("b", modifiers: [.command, .option]).hidden()
        Button("") { variablesPresented.toggle(); if variablesPresented { drawerMode = "variables" } }
            .keyboardShortcut("v", modifiers: [.command, .option]).hidden()
    }

    private var dropHint: some View {
        ContentUnavailableView("Drop a .NET assembly", systemImage: "arrow.down.doc",
            description: Text("Drag a .dll or .exe here, or use ⌘O"))
    }

    private func analyzeSelection() {
        guard let id = selection, let item = store.find(id) else { return }
        drawerMode = "analyzer"
        analyzer.analyze(nodeId: item.node.id, label: item.node.label, kind: item.node.kind)
    }

    private var mcpRunning: Bool { if case .running = mcp.state { return true }; return false }

    // Only type/member nodes decompile; asm/ns/res/resfolder show the inspector or a resource view.
    private func isDecompilable(_ id: String?) -> Bool {
        guard let id else { return false }
        return id.hasPrefix("type:") || id.hasPrefix("member:")
    }

    private func loadDropped(_ providers: [NSItemProvider]) {
        for p in providers {
            _ = p.loadObject(ofClass: URL.self) { url, _ in
                guard let url else { return }
                Task { await engine.load(paths: [url.path]) }
            }
        }
    }
}
