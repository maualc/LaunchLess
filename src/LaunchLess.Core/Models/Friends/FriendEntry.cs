using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LaunchLess.Desktop.Models.Friends;

/// <summary>One platform account of a friend, as the lists show it.</summary>
public sealed record FriendAccountEntry(
    long AccountId,
    string Provider,
    string ProviderName,
    string DisplayName,
    string ExternalId,
    string? AvatarPath,
    FriendAvailability Availability,
    string ActivityText,
    string? GameTitle,
    long? LinkedGameId,
    Uri? ProfileUri,
    Uri? ChatUri,
    bool Experimental);

/// <summary>
/// A person of the unified list. The same object stays in the lists while its details change, so a list that shows it keeps
/// its place and focus when a friend starts playing or comes online.
/// </summary>
public sealed class FriendEntry(long personId) : INotifyPropertyChanged
{
    private string? _nickname;
    private string _primaryName = "";
    private string _otherNames = "";
    private string? _avatarPath;
    private string? _customAvatarPath;
    private FriendAvailability _availability;
    private string _activityText = "";
    private string? _gameTitle;
    private long? _linkedGameId;
    private bool _isFavorite;
    private IReadOnlyList<string> _providers = [];
    private IReadOnlyList<FriendAccountEntry> _accounts = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public long PersonId { get; } = personId;

    /// <summary>The nickname given here, or null.</summary>
    public string? Nickname { get => _nickname; set { if (Set(ref _nickname, value)) Names(); } }
    /// <summary>The name of the friend's first account.</summary>
    public string PrimaryName { get => _primaryName; set { if (Set(ref _primaryName, value)) Names(); } }
    /// <summary>The platform names under the nickname, or the other platform names when they differ.</summary>
    public string OtherNames { get => _otherNames; set => Set(ref _otherNames, value); }
    public string Name => string.IsNullOrWhiteSpace(Nickname) ? PrimaryName : Nickname!;
    public bool HasNickname => !string.IsNullOrWhiteSpace(Nickname);
    public string Initials => InitialsOf(Name);
    public string? AvatarPath { get => _avatarPath; set => Set(ref _avatarPath, value); }
    /// <summary>The custom local profile picture assigned in LaunchLess, or null when using the platform picture.</summary>
    public string? CustomAvatarPath { get => _customAvatarPath; set { if (Set(ref _customAvatarPath, value)) Notify(nameof(HasCustomAvatar)); } }
    public bool HasCustomAvatar => !string.IsNullOrWhiteSpace(CustomAvatarPath);
    public FriendAvailability Availability
    {
        get => _availability;
        set { if (Set(ref _availability, value)) { Notify(nameof(IsOnline)); Notify(nameof(IsPlaying)); } }
    }
    public bool IsOnline => Availability >= FriendAvailability.Away;
    public bool IsPlaying => Availability == FriendAvailability.Playing;
    public string ActivityText { get => _activityText; set => Set(ref _activityText, value); }
    public string? GameTitle { get => _gameTitle; set => Set(ref _gameTitle, value); }
    /// <summary>The library game the friend is playing, when it is in this library.</summary>
    public long? LinkedGameId { get => _linkedGameId; set { if (Set(ref _linkedGameId, value)) Notify(nameof(HasLinkedGame)); } }
    public bool HasLinkedGame => LinkedGameId is not null;
    public bool IsFavorite { get => _isFavorite; set => Set(ref _isFavorite, value); }
    public IReadOnlyList<string> Providers { get => _providers; set => Set(ref _providers, value); }
    public IReadOnlyList<FriendAccountEntry> Accounts
    {
        get => _accounts;
        set { if (Set(ref _accounts, value)) Notify(nameof(HasSeveralAccounts)); }
    }
    public bool HasSeveralAccounts => Accounts.Count > 1;

    /// <summary>The text a search matches: nickname and every platform name.</summary>
    public bool Matches(string search) =>
        string.IsNullOrWhiteSpace(search)
        || Name.Contains(search.Trim(), StringComparison.CurrentCultureIgnoreCase)
        || Accounts.Any(account => account.DisplayName.Contains(search.Trim(), StringComparison.CurrentCultureIgnoreCase));

    public static string InitialsOf(string name)
    {
        var words = name.Split([' ', '_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
        var letters = words.Length >= 2
            ? new string([char.ToUpperInvariant(words[0][0]), char.ToUpperInvariant(words[1][0])])
            : name.Trim().Length > 0 ? char.ToUpperInvariant(name.Trim()[0]).ToString() : "?";
        return letters;
    }

    private void Names()
    {
        Notify(nameof(Name));
        Notify(nameof(HasNickname));
        Notify(nameof(Initials));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(property!);
        return true;
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
