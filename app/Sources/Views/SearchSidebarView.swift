import SwiftUI

struct SearchSidebarView: View {
    @ObservedObject var store: SearchStore
    @Binding var selection: String?
    @FocusState var focused: Bool
    private let kinds = ["type", "method", "field", "property", "string"]

    var body: some View {
        VStack(spacing: 6) {
            TextField("Search…", text: $store.query).textFieldStyle(.roundedBorder).focused($focused).padding(.horizontal, 8)
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 6) {
                    ForEach(kinds, id: \.self) { k in
                        Toggle(k.capitalized, isOn: Binding(
                            get: { store.kinds.contains(k) },
                            set: { on in if on { store.kinds.insert(k) } else { store.kinds.remove(k) }; store.rerun() }))
                        .toggleStyle(.button).controlSize(.small)
                    }
                }.padding(.horizontal, 8)
            }
            List(store.results, selection: $selection) { r in
                Label { Text(r.label); Text(r.context).font(.caption).foregroundStyle(.secondary).lineLimit(1) }
                    icon: { Image(systemName: "circle.fill").font(.system(size: 6)) }
                    .tag(r.nodeId)
            }
        }
        .onAppear { focused = true }
    }
}
