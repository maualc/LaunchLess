using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.ViewModels;

public sealed record LibraryGridRow(IReadOnlyList<Game> Games)
{
    public bool Equals(LibraryGridRow? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Games.Count != other.Games.Count) return false;
        for (var i = 0; i < Games.Count; i++)
        {
            if (!Equals(Games[i], other.Games[i])) return false;
        }
        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Games.Count);
        for (var i = 0; i < Games.Count; i++)
        {
            hash.Add(Games[i].Id);
        }
        return hash.ToHashCode();
    }
}
