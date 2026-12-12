import Foundation
import DropSpaceCore

// Cancellation must be visible synchronously to a late callback, even if the
// lookup's actor is suspended while a native view publishes the previous row.
final class LyricsSearchCancellation: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false
    var isCancelled: Bool { lock.withLock { value } }
    func cancel() { lock.withLock { value = true } }
}

struct LyricsSearchSnapshot: Sendable {
    var document: LyricsDocument
    var completed = Set<LyricsProvider>()
    var reported = Set<LyricsProvider>()
    var sufficient = Set<LyricsProvider>()
    var failedProviders = Set<LyricsProvider>()
    var unavailable = Set<LyricsProvider>()
    var ambiguitySources: [LyricsProvider] = []
    var usingFallback = false
    var failures: [String] = []
    var completedProviders: Int { completed.subtracting(failedProviders).subtracting(unavailable).count }
}

actor LyricsSearchSession {
    private let query: LyricsQuery
    private let primary: LyricsProvider
    private let backup: LyricsProvider?
    private let hasOtherSources: Bool
    private let cancelled: LyricsSearchCancellation
    private let signal: AsyncStream<Void>.Continuation
    private let preview: @Sendable (LyricsDocument) async -> Void
    private var state: LyricsSearchSnapshot
    private var competing: [(LyricsProvider, LyricsMatch)] = []
    private var ambiguous = Set<LyricsProvider>()
    private var retired = Set<LyricsProvider>()
    private var closed = false, publishing = false
    private var pendingPublication: LyricsDocument?

    init(query: LyricsQuery, primary: LyricsProvider, backup: LyricsProvider?, hasOtherSources: Bool, cancelled: LyricsSearchCancellation,
         signal: AsyncStream<Void>.Continuation, preview: @escaping @Sendable (LyricsDocument) async -> Void) {
        self.query = query; self.primary = primary; self.backup = backup; self.hasOtherSources = hasOtherSources
        self.cancelled = cancelled; self.signal = signal; self.preview = preview
        state = .init(document: .init(lines: [], provider: primary))
    }
    func snapshot() -> LyricsSearchSnapshot { state }
    func retire(_ sources: Set<LyricsProvider>) { retired.formUnion(sources) }

    func close(fallback: LyricsDocument?) -> LyricsSearchSnapshot {
        closed = true
        pendingPublication = nil
        if let best = state.document.match {
            let evidence = LyricsSelection.recordingEvidence(query, best)
            if !ambiguous.contains(state.document.provider), LyricsSelection.hasAllEvidence(query, best) { ambiguous = [] }
            for (provider, other) in competing where LyricsSelection.recordingEvidence(query, other) == evidence &&
                LyricsMatcher.conflictingCandidates(query, best, other) { ambiguous.insert(provider) }
            if !ambiguous.isEmpty { ambiguous.insert(state.document.provider) }
        }
        if !ambiguous.isEmpty {
            state.ambiguitySources = (LyricsSelection.online + [.localLrc]).filter(ambiguous.contains)
            state.document = .init(lines: [], provider: primary)
            state.document.bodyQuality = .ambiguous
        } else if let fallback, !state.failures.isEmpty || state.completedProviders == 0 {
            let selected = choose(fallback)
            state.usingFallback = selected != state.document
            state.document = selected
        }
        return state
    }
    private func choose(_ document: LyricsDocument) -> LyricsDocument {
        LyricsSelection.choose(state.document, document, query: query, primary: primary, backup: backup)
    }
    func report(_ candidate: LyricsDocument) async {
        guard !cancelled.isCancelled else { return }
        if !closed, retired.contains(candidate.provider) { return }
        if candidate.bodyQuality == .ambiguous {
            if !closed { ambiguous.insert(candidate.provider) }
            return
        }
        let value = LyricsSelection.validate(candidate, query: query)
        guard LyricsSelection.usable(value), let match = value.match else { return }
        if closed {
            // A late native translation may supersede local AI only for the
            // frozen recording. A retired source cannot open a second search.
            guard candidate.match?.trackIdentity == query.trackIdentity,
                  value.translationAdmission?.decision == .providerTarget,
                  LyricsLanguagePolicy.current(value, target: query.preferredTranslationLanguage),
                  LyricsSelection.canUpgrade(state.document, to: value), choose(value) != state.document else { return }
            state.document = value
            pendingPublication = value
        } else {
            state.reported.insert(value.provider)
            if !LyricsSelection.needsMoreSources(query, value) { state.sufficient.insert(value.provider) }
            let compare = LyricsMatcher.needsRecordingComparison(query, match)
            if compare, !competing.contains(where: { $0.0 == value.provider && $0.1 == match }) { competing.append((value.provider, match)) }
            let next = choose(value)
            if next != state.document {
                state.document = next
                if !compare, !hasOtherSources || LyricsSelection.hasAllEvidence(query, match) { pendingPublication = next }
            }
            signal.yield(())
        }
        // One publisher drains replacements in order. Actor reentrancy cannot
        // allow an older original callback to overwrite a native translation.
        guard !publishing else { return }
        publishing = true
        while let value = pendingPublication, !cancelled.isCancelled {
            pendingPublication = nil; await preview(value)
        }
        pendingPublication = nil; publishing = false
    }
    func finished(_ kind: LyricsProvider, reply: LyricsProviderReply) async {
        guard !closed, !cancelled.isCancelled, !retired.contains(kind) else { return }
        if let value = reply.document { await report(value) }
        guard !closed, !cancelled.isCancelled, !retired.contains(kind) else { return }
        state.completed.insert(kind)
        if let failure = reply.failure { state.failedProviders.insert(kind); state.failures.append("\(kind.rawValue): \(failure)") }
        if reply.accessUnavailable { state.unavailable.insert(kind) }
        if let document = reply.document, !LyricsSelection.needsMoreSources(query, document) { state.sufficient.insert(kind) }
        else { state.sufficient.remove(kind) }
        signal.yield(())
    }
}
