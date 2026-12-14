using DropSpace.Core.Models;

namespace DropSpace.Core.Agent;

// Persisted bit positions. New categories require explicit grants.
[Flags]
public enum AgentAccess
{
    None = 0,
    Space = 1,
    Clipboard = 2,
    Recent = 4,
    Music = 8,
    Downloads = 16,
    Sharing = 32,
    Extensions = 64,
    System = 128,
    Preferences = 256,
    Control = 512,
    Content = Space | Clipboard | Recent,
    AllData = Content | Music | Downloads | Sharing | Extensions | System | Preferences,
    Full = AllData | Control,
}

public static class AgentAccessPolicy
{
    public static bool Valid(AgentAccess access) =>
        access == AgentAccess.Full || (access & ~AgentAccess.AllData) == 0;

    public static bool Allows(this AgentAccess access, ItemSource source) => source switch
    {
        ItemSource.Space => access.HasFlag(AgentAccess.Space),
        ItemSource.Clipboard => access.HasFlag(AgentAccess.Clipboard),
        ItemSource.Recent => access.HasFlag(AgentAccess.Recent),
        _ => false,
    };

    // An unclassified read must not become available to a restricted binding.
    // Commands that combine sources need all of them unless they project explicitly.
    public static bool Allows(this AgentAccess access, AppAgentCommand command)
    {
        if (access == AgentAccess.Full) return true;
        if (command.Mutates) return false;
        return command.Name switch
        {
            "items.query" or "items.get" or "items.read_text" or "items.read_bytes" or
                "items.preview" or "actions.list" => (access & AgentAccess.Content) != 0,
            "reference.state" => access.HasFlag(AgentAccess.Content),
            "clipboard.status" or "clipboard.clear_preview" => access.HasFlag(AgentAccess.Clipboard),
            "recent.directories" => access.HasFlag(AgentAccess.Recent),
            "music.state" or "music.window_state" or "music.qq_status" or "music.netease_inspect" or
                "lyrics.get" or "ai.status" or "ai.model_inspect" => access.HasFlag(AgentAccess.Music),
            "downloads.list" or "downloads.get" => access.HasFlag(AgentAccess.Downloads),
            "devices.status" or "devices.list" or "devices.discover" or "clipboard.peers" or
                "transfers.list" or "transfers.history" => access.HasFlag(AgentAccess.Sharing),
            "shares.list" or "shares.get_nearby" => access.HasFlag(AgentAccess.Sharing | AgentAccess.Content),
            "dlc.list" or "modules.list" or "modules.settings_get" => access.HasFlag(AgentAccess.Extensions),
            "widgets.state" or "activities.state" or "volume.state" => access.HasFlag(AgentAccess.System),
            "settings.get" or "app.state" or "storage.status" or "updates.status" => access.HasFlag(AgentAccess.Preferences),
            "island.state" => access == AgentAccess.AllData,
            _ => false,
        };
    }
}
