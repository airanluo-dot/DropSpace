import Foundation

public enum SettingsMerge {
    /// Upgrade a previous profile without writing it until the next successful edit.
    /// Fresh installations use automatic connections. A Beta 1 user's manual ceiling
    /// and saved translation target continue to mean what they did before upgrading.
    public static func decodeStored(_ data: Data) throws -> AppSettings {
        guard var stored = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw DropSpaceError.storage("Expected a settings object")
        }
        if stored["automaticDownloadConnections"] == nil { stored["automaticDownloadConnections"] = false }
        if stored["lyricsTranslationTargetExplicit"] == nil {
            stored["lyricsTranslationTargetExplicit"] = stored["lyricsTranslationTarget"] != nil
        }
        if var appearance = stored["islandAppearance"] as? [String: Any], appearance["idleContent"] == nil {
            appearance["idleContent"] = appearance["showLogoWhenIdle"] as? Bool == true ? "logo" : "empty"
            stored["islandAppearance"] = appearance
        }
        func overlay(_ base: Any, _ value: Any) -> Any {
            guard var base = base as? [String: Any], let value = value as? [String: Any] else { return value }
            for (key, item) in value { base[key] = base[key].map { overlay($0, item) } ?? item }
            return base
        }
        let defaults = try JSONSerialization.jsonObject(with: JSONEncoder().encode(AppSettings()))
        let merged = try JSONSerialization.data(withJSONObject: overlay(defaults, stored))
        return try JSONDecoder().decode(AppSettings.self, from: merged).validated()
    }

    /// Merge edits from an older form snapshot into the latest saved preferences.
    public static func merge(baseline: AppSettings,requested: AppSettings,latest: AppSettings) throws -> AppSettings {
        func object(_ settings: AppSettings) throws -> [String:Any] { try JSONSerialization.jsonObject(with:JSONEncoder().encode(settings)) as! [String:Any] }
        func equal(_ a: Any?,_ b: Any?) -> Bool {
            guard let a,let b else { return a == nil && b == nil }
            return (a as? NSObject)?.isEqual(b) == true
        }
        func apply(_ base: [String:Any],_ requested: [String:Any],_ latest: [String:Any]) -> [String:Any] {
            var result = latest
            for key in Set(base.keys).union(requested.keys) where !equal(base[key],requested[key]) {
                if let b = base[key] as? [String:Any],let r = requested[key] as? [String:Any],let l = latest[key] as? [String:Any] { result[key] = apply(b,r,l) }
                else { result[key] = requested[key] }
            }
            return result
        }
        let value = try apply(object(baseline),object(requested),object(latest))
        return try JSONDecoder().decode(AppSettings.self, from: JSONSerialization.data(withJSONObject: value))
            .validated(replacing: latest)
    }
}
