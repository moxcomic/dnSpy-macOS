import SwiftUI

@main
struct dnSpyApp: App {
    @StateObject private var engine = EngineClient.shared

    var body: some Scene {
        WindowGroup {
            WorkspaceView().environmentObject(engine)
        }
        .windowStyle(.titleBar)
    }
}
