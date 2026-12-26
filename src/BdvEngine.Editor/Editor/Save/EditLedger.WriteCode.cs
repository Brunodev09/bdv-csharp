using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

// Code the editor writes itself (an object added to a scene's Create), saved like an inspector edit: one undo step that
// survives the reload it causes.
public sealed partial class EditLedger
{
    /// <summary>Write <paramref name="changes"/> as one undoable step called <paramref name="what"/>. A file with
    /// unsaved edits in the Source panel is refused, so neither edit is lost.</summary>
    internal void WriteCode(IReadOnlyList<CodeChange> changes, string what)
    {
        foreach (var change in changes)
        {
            if (S.Source.Find(change.File) is { Dirty: true })
            {
                string name = Path.GetFileName(change.File);
                throw new InvalidOperationException($"{name} has unsaved edits in Source: save or undo them first");
            }
        }
        var journal = new Journal();
        journal.Lines.Add(what);
        foreach (var change in changes)
        {
            File.WriteAllText(change.File, change.After);
            journal.Files.Add((change.File, change.Before, change.After));
        }
        S.Undo.Push(new SavedEditsCommand(this, journal), execute: false);
        KeepAcrossReload(journal);
        Changed?.Invoke();
    }

    /// <summary>How many objects one run of the line makes. A scene started three times has run its lines three times:
    /// that does not make them shared, as a loop's line is.</summary>
    private static int MadeAtOnce(CreationSite? site, SimObject? node)
    {
        int made = site?.Count ?? 1;
        int starts = node != null && SceneBoard.SceneOf(node) is { } scene ? Math.Max(1, scene.Starts) : 1;
        return (made + starts - 1) / starts;
    }

    /// <summary>The hot reload replaces the editor's shell: the host keeps the step for the next one's undo
    /// stack.</summary>
    private void KeepAcrossReload(Journal journal)
    {
        if (S.Host?.Store is not { } store)
            return;
        var kept = store.TryGetValue(JournalKey, out var text) ? JsonNode.Parse(text) as JsonArray : null;
        kept ??= new JsonArray();
        kept.Add(journal.ToJson());
        store[JournalKey] = kept.ToJsonString();
    }
}
