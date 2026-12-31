import SwiftUI

@main
struct FerryApp: App {
    @State private var model = AppModel()
    @Environment(\.scenePhase) private var phase

    var body: some Scene {
        WindowGroup {
            HomeView(model: model)
                .tint(Theme.accent)
                .onOpenURL { model.send(files: [$0]) } // "Open in Ferry" from another app.
        }
        .onChange(of: phase, initial: true) { _, now in model.entered(now) }
    }
}
