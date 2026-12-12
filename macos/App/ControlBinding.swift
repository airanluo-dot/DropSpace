import SwiftUI

/// Keep the conversion to SwiftUI's dynamically isolated closures generic.
/// Swift 6.3.3 otherwise fails in IRGen for a concrete @isolated(any) Double
/// setter. AppKit and SwiftUI edits in this app all run on the main actor.
@MainActor @inline(never)
func controlBinding<Value>(get: @escaping @MainActor () -> Value,
                           set: @escaping @MainActor (Value) -> Void) -> Binding<Value> {
    Binding(get: { get() }, set: { set($0) })
}
