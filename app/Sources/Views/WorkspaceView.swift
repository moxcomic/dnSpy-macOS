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
    @State private var drawerMode = "analyzer"
    @State private var debugPresented = false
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
        .task { await engine.start() }
        .onChange(of: engine.assemblies) { _, a in store.setRoots(a) }
        .onChange(of: selection) { _, id in
            if let id { history.visit(id) }
            inspector.load(id)
            Task { await code.show(nodeId: isDecompilable(id) ? id : nil) }
        }
        .onChange(of: analyzer.isPresented) { _, on in if !on && debugPresented { drawerMode = "debug" } }
        .onChange(of: debugPresented) { _, on in if !on && analyzer.isPresented { drawerMode = "analyzer" } }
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
        if analyzer.isPresented || debugPresented {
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
                Picker("", selection: $drawerMode) { Text("Analyzer").tag("analyzer"); Text("Debug").tag("debug") }
                    .pickerStyle(.segmented).frame(width: 200).padding(.vertical, 4)
                if drawerMode == "debug" {
                    DebugPanel(store: debug, onNavigate: { id in selection = id }, onClose: { debugPresented = false })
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

    @ViewBuilder private var codePane: some View {
        Group {
            if let sel = selection, sel.hasPrefix("res:") {
                ResourceView(nodeId: sel)
            } else if code.text.isEmpty {
                ContentUnavailableView("Select a type", systemImage: "curlybraces")
            } else {
                CodeTextView(result: code.result, scrollToLine: code.scrollTarget,
                             onNavigate: { id in selection = id })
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
