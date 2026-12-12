import AppKit
import DropSpaceCore
import DropSpaceInfrastructure

extension WorkspaceModel {
    var isItemSection: Bool { ["space", "clipboard", "pinned", "recent"].contains(section) }
    var hasFilters: Bool { sourceFilter != nil || statusFilter != nil || kindFilter != nil || pinnedFilter }
    var isSearching: Bool { !search.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }

    var workspaceQuery: ItemQuery {
        let sectionSource: ItemSource? = switch section {
        case "space": .space
        case "clipboard": .clipboard
        case "recent": .recent
        default: nil
        }
        var query = ItemQuery(source: sourceFilter ?? (isSearching ? nil : sectionSource),
                              pinnedOnly: (section == "pinned" && !isSearching) || pinnedFilter, text: search)
        query.limit = 200
        query.kind = kindFilter
        query.status = statusFilter
        return query
    }

    func clearFilters() {
        sourceFilter = nil; kindFilter = nil; statusFilter = nil; pinnedFilter = false
    }

    /// User navigation invalidates in-flight gestures. A passive clipboard
    /// change can refresh results without cancelling a Finder drag.
    func resetQuery() {
        queryGeneration += 1
        let query = workspaceQuery
        let debounce = previousQuery?.text != query.text && isSearching
        previousQuery = query
        selection.removeAll()
        items = []
        expandedBatches.removeAll()
        fullyPinnedBatches.removeAll()
        nextCursor = nil
        readPage(query, debounce: debounce)
    }

    func loadMore() {
        guard let nextCursor, !loadingItems else { return }
        readPage(workspaceQuery, after: nextCursor)
    }

    func refresh() { refresh(affectedSource: nil) }

    func refresh(affectedSource: ItemSource?) {
        guard ready, !isQuitting, let store else { return }
        if isItemSection {
            let query = workspaceQuery
            if previousQuery != query { resetQuery() }
            // A clipboard write cannot change a source-specific Space query.
            // Keep its in-flight page read and loaded selection intact.
            else if affectedSource == nil || query.source == nil || query.source == affectedSource {
                readPage(query)
            }
        }
        islandItemsTask?.cancel()
        islandItemsTask = Task { [weak self] in
            do {
                var query = ItemQuery(source: .space)
                query.limit = 50
                let space = try await store.cards(query).items
                let count = try await store.visibleCount(source: .space)
                query.source = .clipboard
                let history = try await store.cards(query).items
                query.source = .recent
                let recent = try await store.cards(query).items
                try Task.checkCancellation()
                guard let self, !isQuitting else { return }
                islandSpace = space
                islandSpaceCount = count
                islandClipboard = history
                islandRecent = recent
                island?.retrieval.refresh()
                island?.refresh()
            } catch is CancellationError { }
            catch { if !Task.isCancelled { self?.error = error.localizedDescription } }
        }
    }

    private func readPage(_ query: ItemQuery, after cursor: ItemCursor? = nil, debounce: Bool = false) {
        refreshTask?.cancel()
        refreshGeneration += 1
        let run = refreshGeneration
        queryFailed = false
        loadingItems = false
        guard ready, isItemSection, !isQuitting, let store else { return }
        loadingItems = true
        var requested = query
        // Keep the established result depth across passive updates. A user
        // paging forward reads only the next page, even on deep timelines.
        if cursor == nil { requested.limit = max(query.limit, items.count) }
        refreshTask = Task { [weak self] in
            defer { if self?.refreshGeneration == run { self?.loadingItems = false } }
            do {
                if debounce { try await Task.sleep(for: .milliseconds(180)) }
                let page = try await store.cards(requested, after: cursor)
                try Task.checkCancellation()
                guard let self, run == refreshGeneration, query == workspaceQuery else { return }
                if cursor == nil {
                    fullyPinnedBatches = page.fullyPinnedBatches
                    items = page.items
                } else {
                    fullyPinnedBatches.formUnion(page.fullyPinnedBatches)
                    let existing = Set(items.map(\.id))
                    items.append(contentsOf: page.items.filter { !existing.contains($0.id) })
                }
                nextCursor = page.nextCursor
            } catch is CancellationError { }
            catch {
                guard let self, !Task.isCancelled, run == refreshGeneration else { return }
                queryFailed = true
                self.error = error.localizedDescription
            }
        }
    }
}
