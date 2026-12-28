using System.Collections.ObjectModel;
using System.ComponentModel;

namespace SessionHopper.App;

/// <summary>
/// Something a screen shows. <see cref="PropertyChanged"/> always comes on the screen's thread and names no property: read again what you show.
/// It also comes after an action that failed, so a switch the user moved goes back to what is true.
/// </summary>
public abstract class Observable : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs Everything = new("");

    public event PropertyChangedEventHandler? PropertyChanged;

    internal virtual void Tell() => PropertyChanged?.Invoke(this, Everything);
}

/// <summary>How an action went.</summary>
/// <param name="Problem">Why it did not work, in a sentence for the user. Null: it worked.</param>
/// <param name="Note">It worked, and this is worth knowing.</param>
public readonly record struct Outcome(string? Problem, string? Note = null)
{
    public bool Worked => Problem is null;

    /// <summary>What to show, if anything.</summary>
    public string? Text => Problem ?? Note;

    internal static Task<Outcome> Done { get; } = Task.FromResult(default(Outcome));
    internal static Task<Outcome> Failed(string problem) => Task.FromResult(new Outcome(problem));
}

/// <summary>A list that is equal to another one with equal items, so that a record holding it compares by content.</summary>
public sealed class ItemList<T>(IEnumerable<T> items) : ReadOnlyCollection<T>([.. items]), IEquatable<ItemList<T>>
{
    public bool Equals(ItemList<T>? other) => other is not null && this.SequenceEqual(other);
    public override bool Equals(object? obj) => Equals(obj as ItemList<T>);
    public override int GetHashCode() => Count == 0 ? 0 : HashCode.Combine(Count, this[0]);
}
