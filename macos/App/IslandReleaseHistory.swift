import SwiftUI
import DropSpaceCore

struct IslandReleaseHistory: View {
    let model: WorkspaceModel
    let controller: IslandController
    @State private var limit = 5
    @Environment(\.colorScheme) private var scheme
    @Environment(\.colorSchemeContrast) private var contrast
    private var entries: [MacRelease] { MacReleaseHistory.entries(channel: model.settings.updateChannel) }
    private var narrow: Bool { controller.expandedGeometry.width < 580 }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(model.ui("ReleaseHistoryTitle")).font(.title.weight(.semibold)).accessibilityAddTraits(.isHeader)
                Spacer()
                Button(model.ui("CommonClose"), systemImage: "xmark", action: controller.dismiss)
                    .labelStyle(.iconOnly).frame(width: 32, height: 32)
                    .buttonStyle(.plain).help(model.ui("CommonClose")).accessibilityIdentifier("CloseReleaseHistory")
            }
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 16) {
                    ForEach(entries.prefix(limit)) { release in
                        Divider()
                        row(release)
                    }
                    if entries.isEmpty { Text(model.ui("Mac.NoStableHistory")).foregroundStyle(.secondary) }
                    if limit < entries.count {
                        Button { limit += 5 } label: {
                            Text(model.ui("ReleaseHistoryLoadMore")).font(.headline).foregroundStyle(gradient("more"))
                        }
                        .buttonStyle(.plain)
                        .frame(maxWidth: .infinity).accessibilityIdentifier("LoadMoreReleaseHistory")
                    }
                }.textSelection(.enabled).padding(.trailing, 8).padding(.bottom, 14)
            }.id(model.settings.updateChannel)
        }
        .padding(.horizontal, narrow ? 18 : 32).padding(.vertical, narrow ? 12 : 20)
        .onChange(of: model.settings.updateChannel) { limit = 5 }
    }

    private func row(_ release: MacRelease) -> some View {
        let layout = narrow ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
            : AnyLayout(HStackLayout(alignment: .top, spacing: 24))
        return layout {
            VStack(alignment: .leading, spacing: 3) {
                Text(release.displayVersion).font(.title2.weight(.semibold)).foregroundStyle(gradient(release.tag))
                Text(release.preview ? "Preview" : model.ui(release.beta ? "UpdateChannelBeta.Content" : "UpdateChannelStable.Content"))
                    .foregroundStyle(.secondary)
                if let day = release.published(model.ui.language) { Text(day).foregroundStyle(.secondary) }
            }.frame(width: narrow ? nil : 195, alignment: .leading)
            VStack(alignment: .leading, spacing: 9) {
                ForEach(Array(release.notes(model.ui.language).enumerated()), id: \.offset) { number, note in
                    HStack(alignment: .firstTextBaseline, spacing: 8) {
                        Text("\(number + 1):").fontWeight(.semibold).foregroundStyle(gradient("\(release.tag)-\(number)"))
                        Text(note).fixedSize(horizontal: false, vertical: true)
                    }.accessibilityElement(children: .combine)
                }
            }.font(.system(size: 15)).frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func gradient(_ key: String) -> LinearGradient {
        let values = MacReleaseHistory.gradient(key)
        let gain = scheme == .light ? (contrast == .increased ? 0.46 : 0.64) : 1.0
        let colors = values.map { number in
            Color(.sRGB, red: Double(number >> 16 & 255) * gain / 255, green: Double(number >> 8 & 255) * gain / 255,
                  blue: Double(number & 255) * gain / 255)
        }
        return LinearGradient(colors: colors.isEmpty ? [.primary] : colors, startPoint: .leading, endPoint: .trailing)
    }
}
