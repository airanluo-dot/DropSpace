using DropSpace.Core.Models;
using DropSpace.Core.Preview;
using DropSpace.Core.Content;

namespace DropSpace.Core.Actions;

public enum QuickActionProfile
{
    File = 1,
    Image = 2,
    Text = 3,
    Url = 4,
}

public sealed record QuickActionPreference(
    bool IsAutomatic,
    ItemActionId? First,
    ItemActionId? Second,
    ItemActionId? Third)
{
    public static QuickActionPreference Automatic { get; } = new(true, null, null, null);

    public IReadOnlyList<ItemActionId?> Slots => [First, Second, Third];

    public void Validate()
    {
        static bool Invalid(ItemActionId? id) => id.HasValue && !Enum.IsDefined(id.Value);
        if (Invalid(First) || Invalid(Second) || Invalid(Third) ||
            (First.HasValue && (First == Second || First == Third)) || (Second.HasValue && Second == Third))
        {
            throw new ArgumentOutOfRangeException(nameof(QuickActionPreference), "Quick Action slots must contain unique defined action IDs.");
        }
    }
}

public sealed record QuickActionPartition(
    IReadOnlyList<ItemActionCapability> Primary,
    IReadOnlyList<ItemActionCapability> More);

public sealed class QuickActionPreferenceCollection :
    Dictionary<QuickActionProfile, QuickActionPreference>,
    IEquatable<QuickActionPreferenceCollection>
{
    public QuickActionPreferenceCollection()
    {
    }

    public QuickActionPreferenceCollection(IEnumerable<KeyValuePair<QuickActionProfile, QuickActionPreference>> values)
        : base(values.ToDictionary(entry => entry.Key, entry => entry.Value))
    {
    }

    public bool Equals(QuickActionPreferenceCollection? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null && Count == other.Count &&
            this.All(entry => other.TryGetValue(entry.Key, out var value) &&
                              EqualityComparer<QuickActionPreference>.Default.Equals(entry.Value, value));
    }

    public override bool Equals(object? obj) => Equals(obj as QuickActionPreferenceCollection);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var entry in this.OrderBy(entry => entry.Key))
        {
            hash.Add(entry.Key);
            hash.Add(entry.Value);
        }

        return hash.ToHashCode();
    }
}

public static class QuickActionPreferencePolicy
{
    public const int MaximumPrimaryActions = 3;

    public static QuickActionPreferenceCollection CreateAutomaticPreferences() =>
        new(Enum.GetValues<QuickActionProfile>()
            .Select(profile => new KeyValuePair<QuickActionProfile, QuickActionPreference>(profile, QuickActionPreference.Automatic)));

    public static QuickActionProfile? ResolveProfile(ItemSelectionSnapshot selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.IsEmpty)
        {
            return null;
        }

        var profile = GetProfile(selection.Items[0]);
        for (var index = 1; index < selection.Items.Count; index++)
            if (GetProfile(selection.Items[index]) != profile) return null;
        return profile;
    }

    public static QuickActionPartition Partition(
        IReadOnlyList<ItemActionCapability> available,
        ItemSelectionSnapshot selection,
        IReadOnlyDictionary<QuickActionProfile, QuickActionPreference>? preferences)
    {
        ArgumentNullException.ThrowIfNull(available);
        ArgumentNullException.ThrowIfNull(selection);

        // The registry is already ordered. Keep the first available entry
        // for each ID and take at most three slots without sorting every card.
        var more = new List<ItemActionCapability>(available.Count);
        for (var index = 0; index < available.Count; index++)
        {
            var capability = available[index];
            if (!capability.IsAvailable) continue;
            var duplicate = false;
            foreach (var existing in more)
            {
                if (existing.Descriptor.Id != capability.Descriptor.Id) continue;
                duplicate = true;
                break;
            }
            if (!duplicate) more.Add(capability);
        }

        var profile = ResolveProfile(selection);
        var preference = profile is { } resolvedProfile &&
                         preferences is not null &&
                         preferences.TryGetValue(resolvedProfile, out var configured)
            ? configured
            : QuickActionPreference.Automatic;

        preference ??= QuickActionPreference.Automatic;
        preference.Validate();

        var primary = new List<ItemActionCapability>(MaximumPrimaryActions);
        void SelectSlot(ItemActionId? id)
        {
            if (!id.HasValue) return;
            for (var i = 0; i < more.Count; i++)
            {
                if (more[i].Descriptor.Id != id) continue;
                primary.Add(more[i]);
                more.RemoveAt(i);
                return;
            }
        }

        if (preference.IsAutomatic)
        {
            if (profile == QuickActionProfile.Image)
            {
                SelectSlot(ItemActionId.ResizeImage);
                SelectSlot(ItemActionId.ConvertImage);
                SelectSlot(ItemActionId.StripMetadata);
            }
            while (primary.Count < MaximumPrimaryActions && more.Count > 0)
            {
                primary.Add(more[0]);
                more.RemoveAt(0);
            }
        }
        else
        {
            SelectSlot(preference.First);
            SelectSlot(preference.Second);
            SelectSlot(preference.Third);
        }
        return new QuickActionPartition(primary, more);
    }

    private static QuickActionProfile GetProfile(DropItemSnapshot item) => item.Kind switch
    {
        _ when ItemContentPolicy.IsImage(item.Kind, item.Extension, item.MimeType) => QuickActionProfile.Image,
        ItemKind.Url => QuickActionProfile.Url,
        ItemKind.Text or ItemKind.Code or ItemKind.Color => QuickActionProfile.Text,
        _ => QuickActionProfile.File,
    };
}
