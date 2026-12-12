import Foundation

/// An actor owns this index. Timestamps may arrive out of order, particularly
/// when the sender's clock leads the receiver's by the permitted minute.
struct DropLinkReservations<Value: Hashable & Sendable>: Sendable {
    private struct Key: Hashable, Sendable { let peer: UUID; let value: Value }
    private struct Entry: Sendable { let key: Key; let retainedFrom: Date }
    private let capacity: Int
    private let perPeer: Int
    private var counts: [UUID: Int] = [:]
    private var positions: [Key: Int] = [:]
    private var earliest: [Entry] = []

    init(capacity: Int, perPeer: Int) {
        self.capacity = capacity
        self.perPeer = perPeer
    }

    mutating func reserve(peer: UUID, value: Value, now: Date, created: Date? = nil) -> Bool {
        let cutoff = now.addingTimeInterval(-600)
        while let first = earliest.first, first.retainedFrom < cutoff { remove(first.key) }

        let key = Key(peer: peer, value: value)
        guard earliest.count < capacity, counts[peer, default: 0] < perPeer, positions[key] == nil else { return false }
        counts[peer, default: 0] += 1
        positions[key] = earliest.count
        earliest.append(Entry(key: key, retainedFrom: max(now, created ?? now)))
        restoreOrder(at: earliest.count - 1)
        return true
    }

    mutating func release(peer: UUID, value: Value) { remove(Key(peer: peer, value: value)) }

    private mutating func remove(_ key: Key) {
        guard let index = positions.removeValue(forKey: key) else { return }
        if counts[key.peer] == 1 { counts[key.peer] = nil }
        else { counts[key.peer]? -= 1 }
        let last = earliest.removeLast()
        if index < earliest.count {
            earliest[index] = last
            positions[last.key] = index
            restoreOrder(at: index)
        }
    }

    private mutating func restoreOrder(at index: Int) {
        var current = index
        while current > 0 {
            let parent = (current - 1) / 2
            guard earliest[current].retainedFrom < earliest[parent].retainedFrom else { break }
            swap(current, parent)
            current = parent
        }
        while current * 2 + 1 < earliest.count {
            var child = current * 2 + 1
            if child + 1 < earliest.count, earliest[child + 1].retainedFrom < earliest[child].retainedFrom { child += 1 }
            guard earliest[child].retainedFrom < earliest[current].retainedFrom else { break }
            swap(child, current)
            current = child
        }
    }

    private mutating func swap(_ first: Int, _ second: Int) {
        earliest.swapAt(first, second)
        positions[earliest[first].key] = first
        positions[earliest[second].key] = second
    }

    mutating func clear() { counts.removeAll(); positions.removeAll(); earliest.removeAll() }
}
