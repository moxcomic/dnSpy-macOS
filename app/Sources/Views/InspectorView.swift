import SwiftUI

/// Right-pane metadata inspector: a sectioned list of label→value rows; refTarget rows navigate.
struct InspectorView: View {
    @ObservedObject var store: InspectorStore
    var onNavigate: (String) -> Void

    var body: some View {
        if let r = store.result, !r.sections.isEmpty {
            List {
                ForEach(r.sections) { section in
                    Section(section.heading) {
                        ForEach(section.rows) { row in rowView(row) }
                    }
                }
            }
            .listStyle(.inset)
            .navigationTitle(r.title)
        } else {
            ContentUnavailableView("Nothing to inspect", systemImage: "info.circle",
                                   description: Text("Select a type, member, or resource."))
        }
    }

    @ViewBuilder private func rowView(_ row: InspectRow) -> some View {
        HStack(alignment: .top) {
            Text(row.label).foregroundStyle(.secondary).frame(width: 120, alignment: .leading)
            if let target = row.refTarget {
                Button(row.value) { onNavigate(target) }
                    .buttonStyle(.link).multilineTextAlignment(.leading)
            } else {
                Text(row.value).textSelection(.enabled)
            }
            Spacer(minLength: 0)
        }
        .font(.callout)
    }
}
