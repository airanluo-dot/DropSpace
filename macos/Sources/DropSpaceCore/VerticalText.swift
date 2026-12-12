import Foundation

/// ICU's Unicode Vertical_Orientation property (UAX #50) matches the Windows
/// column. Keep ligatures and bidi shaping across an entire sideways run.
public enum VerticalText {
    public struct Segment: Equatable, Sendable {
        public let text: String
        public let range: NSRange
        public let upright: Bool
    }

    private static let uprightOrEmoji = try! NSRegularExpression(pattern: #"^[\p{vo=U}\p{vo=Tu}]|[\uFE0F\u20E3]"#)
    private static let strong = try! NSRegularExpression(pattern: #"([\p{bc=R}\p{bc=AL}])|\p{bc=L}"#)

    public static func rightToLeft(_ text: String) -> Bool {
        guard let match = strong.firstMatch(in: text, range: NSRange(location: 0, length: text.utf16.count)) else { return false }
        return match.range(at: 1).location != NSNotFound
    }

    public static func segments(_ text: String) -> [Segment] {
        var result: [Segment] = []
        var start = text.startIndex, mark = 0, offset = 0
        func appendSideways(upTo index: String.Index) {
            if offset > mark {
                result.append(Segment(text: String(text[start..<index]),
                                      range: NSRange(location: mark, length: offset - mark), upright: false))
            }
        }
        for index in text.indices {
            let character = text[index]
            if character.isASCII { offset += 1; continue }
            let grapheme = String(character)
            let length = grapheme.utf16.count
            if uprightOrEmoji.firstMatch(in: grapheme, range: NSRange(location: 0, length: length)) != nil {
                appendSideways(upTo: index)
                result.append(Segment(text: grapheme, range: NSRange(location: offset, length: length), upright: true))
                start = text.index(after: index)
                mark = offset + length
            }
            offset += length
        }
        appendSideways(upTo: text.endIndex)
        return result
    }
}
