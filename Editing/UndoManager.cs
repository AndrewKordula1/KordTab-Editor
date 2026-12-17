// KordTab Editor — a guitar tab editor.
// Copyright (C) 2026 Andrew Kordula
//
// This program is free software; you can redistribute it and/or
// modify it under the terms of the GNU Lesser General Public
// License as published by the Free Software Foundation; either
// version 2.1 of the License, or (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU
// Lesser General Public License for more details.
//
// You should have received a copy of the GNU Lesser General Public
// License along with this program; if not, write to the Free Software
// Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA 02110-1301 USA.
//

// KordTab Editor — undo/redo.
//
// A bounded buffer (LIMIT = 100), a canUndo/canRedo state, and
// discarding the redo tail when a new edit is added after an undo.
// Where a classic undo manager stores one undoable edit object
// per action, this manager stores a whole-song memento per action —
// the simplest correct grouping for KordTab, since every edit goes
// through SongEditor. The mementos are FLAT snapshots
// (Models/SongSnapshot), not deep Song.Clone() graphs: a clone of a
// Metropolis-class song allocates ~310 MB and takes seconds, which
// made every edit cost seconds; a snapshot
// capture is a single pass over one growable buffer (~28 MB, tens of
// milliseconds on the same song), snapshot equality is an exact byte
// comparison, and restoring rebuilds the graph into the live Song so
// its identity never changes.
//
// Baseline chain: the manager keeps the snapshot of the song state
// it last vouched for (the state after the last recorded step, undo,
// redo or RecordMemento). A Do() uses it as the step's Before — the
// After is the only fresh capture a clean-chain Do needs. The chain
// is sound because every mutation of the song is supposed to flow
// through this manager (editor ops via Do/DoCompound; the mixer's
// gesture edits are bracketed by RecordMemento, which re-bases the
// chain on the caller's after-state), and a fresh manager is created
// with each SongEditor, i.e. with each song. Because "supposed to"
// is not "guaranteed" — a test, or a dialog writing the model
// directly, can mutate the song between operations — Do and
// DoCompound VERIFY the baseline against a fresh capture of the live
// song and absorb any drift as the new baseline, exactly like the
// old clone-based manager absorbed it by cloning the live state.
// The cost is one extra capture per edit; the alternative (a stale
// Before) silently breaks undo. A Do() whose action reports failure
// also drops the baseline (the action's contract is "no mutation on
// a false return", but if one broke it, the next Do re-captures
// rather than trusting a stale baseline).

using System;
using System.Collections.Generic;
using KordTab.Models;

namespace KordTab.Editing;

/// <summary>One undoable step: the song state before and after one
/// user action, as flat snapshots.</summary>
public sealed class UndoStep
{
    public required string Label { get; init; }
    public required SongSnapshot Before { get; init; }
    public required SongSnapshot After { get; init; }
}

/// <summary>
/// Bounded undo/redo stack over whole-song snapshot mementos,
/// grouped by user action (one step per fret entry / measure insert
/// / paste / ...). LIMIT 100, redo tail discarded on a new edit,
/// CanUndo/CanRedo state. Thread-affine: use from the UI thread only
/// (edits are applied on the editor thread).
/// </summary>
public sealed class UndoManager
{
    /// <summary>Maximum undo steps kept, matching LIMIT.</summary>
    public const int Limit = 100;

    /// <summary>Byte budget for the snapshots retained by the undo
    /// history. Steps chain-share snapshots
    /// (step N's After is step N+1's Before), so retained memory is
    /// roughly (steps + 1) × snapshot size: the largest real song
    /// (Metropolis, ~29,500 notes, 3.23 MB per snapshot) held up to
    /// 326 MB at the 100-step cap. 256 MiB keeps the full 100 steps
    /// for any song whose snapshot is up to ~2.5 MB — typical songs
    /// run 0.1–3 MB per snapshot, so in practice only the very
    /// largest songs trade depth for the cap (Metropolis keeps
    /// ~79 steps). When the budget is exceeded the OLDEST steps are
    /// dropped; the newest step is never dropped, so undo always
    /// works for at least the most recent edit.</summary>
    public const long SnapshotByteBudgetBytes = 256L * 1024 * 1024;

    private readonly List<UndoStep> _steps = new();
    private int _index; // number of steps that can be undone (next-add position)

    /// <summary>The snapshot of the song state this manager last
    /// vouched for (see the file header's baseline-chain note), and
    /// the song instance it belongs to. Null = no baseline; the next
    /// Do captures one from the live song.</summary>
    private SongSnapshot? _baseline;
    private Song? _baselineSong;

    public event EventHandler? Changed;

    public bool CanUndo => _index > 0;
    public bool CanRedo => _index < _steps.Count;
    public string? UndoLabel => CanUndo ? _steps[_index - 1].Label : null;
    public string? RedoLabel => CanRedo ? _steps[_index].Label : null;

    /// <summary>The baseline snapshot for <paramref name="song"/>:
    /// the vouched-for state when it belongs to this song instance
    /// AND still matches the live song; otherwise a fresh capture of
    /// the live song (drift absorbed, never trusted blindly).</summary>
    private SongSnapshot BaselineFor(Song song)
    {
        if (_baseline != null && ReferenceEquals(_baselineSong, song))
        {
            var live = SongSnapshot.Capture(song);
            if (live.ContentEquals(_baseline))
                return _baseline;
            _baseline = live; // external drift: adopt the live state
            return live;
        }
        _baseline = SongSnapshot.Capture(song);
        _baselineSong = song;
        return _baseline;
    }

    /// <summary>
    /// Runs <paramref name="action"/> against <paramref name="song"/> and,
    /// if it returns true and actually changed the song, records one
    /// undo step (labelled <paramref name="label"/>). Returns false
    /// (and records nothing) when the action reports failure — e.g. an
    /// insert that would overflow its measure. A successful action
    /// that changed nothing records no step and — crucially — does
    /// not discard the redo tail. An action that throws
    /// is rolled back to the before-state before the exception
    /// propagates.
    /// </summary>
    public bool Do(Song song, string label, Func<bool> action)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(action);
        if (_compoundDepth > 0)
        {
            // Inside a compound step: run the action but record
            // nothing; the enclosing DoCompound owns the step (and
            // the rollback).
            return action();
        }
        var before = BaselineFor(song);
        bool ok;
        try { ok = action(); }
        catch
        {
            // Roll back: an action that throws halfway must never
            // leave a partially-applied edit behind (PasteMeasure once
            // inserted a header, threw, and left the
            // song corrupt with no undo step to recover through).
            // The live song is the baseline state again afterwards,
            // so the baseline stays valid.
            before.RestoreInto(song);
            throw;
        }
        if (!ok)
        {
            // The action's contract is "no mutation on a false
            // return"; drop the baseline anyway, so a contract
            // violation can never poison the next step's Before.
            _baseline = null;
            _baselineSong = null;
            return false;
        }
        var after = SongSnapshot.Capture(song);
        if (after.ContentEquals(before)) return true; // no-op: no step, redo tail intact
        Push(new UndoStep { Label = label, Before = before, After = after });
        _baseline = after;
        _baselineSong = song;
        return true;
    }

    // --- Compound steps ----------------------------------------------------
    // A user action that is implemented as several editor operations
    // (each of which would record its own step) can be wrapped in one
    // DoCompound so it undoes as a single step. While a compound is
    // open, Do() runs actions without recording; DoCompound records
    // one step at the end when the body succeeded and the song
    // changed, and rolls the whole compound back when the body
    // reports failure or throws. The body's OWN return value governs:
    // an inner operation's success must
    // never rescue a compound whose body reported failure — the
    // compound is atomic, all or nothing. A nested DoCompound takes
    // its own snapshot, so a failing nested body rolls back only its
    // own partial work before the outer body decides what to do.

    private int _compoundDepth;

    public bool DoCompound(Song song, string label, Func<bool> body)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(body);
        if (_compoundDepth > 0)
        {
            var nestedBefore = SongSnapshot.Capture(song);
            _compoundDepth++;
            try
            {
                bool nestedOk = body();
                if (!nestedOk)
                {
                    nestedBefore.RestoreInto(song);
                    return false;
                }
                return true;
            }
            catch
            {
                nestedBefore.RestoreInto(song);
                throw;
            }
            finally
            {
                _compoundDepth--;
            }
        }
        var before = BaselineFor(song);
        _compoundDepth++;
        bool ok;
        try { ok = body(); }
        catch
        {
            // Roll back, and unwind the depth in a finally: a rollback
            // that itself threw must not leak the depth and silently
            // disable undo recording for the rest of the session.
            try { before.RestoreInto(song); }
            finally
            {
                _compoundDepth--;
            }
            throw;
        }
        _compoundDepth--;
        if (!ok)
        {
            // Atomic: a compound whose body reports failure leaves
            // nothing behind — no partial application without an
            // undo step. The live
            // song is the baseline state again, so the baseline
            // stays valid.
            before.RestoreInto(song);
            return false;
        }
        var after = SongSnapshot.Capture(song);
        if (after.ContentEquals(before)) return true;
        Push(new UndoStep { Label = label, Before = before, After = after });
        _baseline = after;
        _baselineSong = song;
        return true;
    }

    /// <summary>Void overload: the action always succeeds and is recorded.</summary>
    public void Do(Song song, string label, Action action)
        => Do(song, label, () => { action(); return true; });

    private void Push(UndoStep step)
    {
        // Discard the redo tail.
        if (_index < _steps.Count) _steps.RemoveRange(_index, _steps.Count - _index);
        _steps.Add(step);
        _index++;
        // Enforce the limit: drop oldest.
        while (_steps.Count > Limit)
        {
            _steps.RemoveAt(0);
            _index--;
        }
        // Byte budget: drop the oldest steps while the
        // retained snapshots exceed the budget. At this point
        // _index == _steps.Count (the redo tail was discarded
        // above), so each removal just shifts the window. The
        // newest step is never dropped.
        while (_steps.Count > 1 && RetainedSnapshotBytesCore() > SnapshotByteBudgetBytes)
        {
            _steps.RemoveAt(0);
            _index--;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Total bytes of the distinct snapshots the retained
    /// steps reference (chain-shared snapshots counted once). The
    /// baseline snapshot is not part of any step and is not
    /// counted.</summary>
    public long RetainedSnapshotBytes => RetainedSnapshotBytesCore();

    private long RetainedSnapshotBytesCore()
    {
        var seen = new HashSet<SongSnapshot>();
        long total = 0;
        foreach (var step in _steps)
        {
            if (seen.Add(step.Before)) total += step.Before.Length;
            if (seen.Add(step.After)) total += step.After.Length;
        }
        return total;
    }

    /// <summary>
    /// Records one undo step from snapshots the caller took itself
    /// (before/after). Used for coalesced edits — e.g. a slider drag,
    /// where the view applies each tick directly and commits a single
    /// step when the gesture ends, instead of one step per tick.
    /// The caller must only call this when the song actually changed.
    /// The pair also re-bases the baseline chain on
    /// <paramref name="after"/>: the caller's contract is that the
    /// live song is in the after state when the gesture commits.
    /// </summary>
    public void RecordMemento(Song before, Song after, string label)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var beforeSnap = SongSnapshot.Capture(before);
        var afterSnap = SongSnapshot.Capture(after);
        // Same no-op rule as Do(): an unchanged snapshot pair records
        // nothing and keeps the redo stack alive.
        if (!beforeSnap.ContentEquals(afterSnap))
            Push(new UndoStep { Label = label, Before = beforeSnap, After = afterSnap });
        // Re-base the chain on the after state. RecordMemento is not
        // given the live song instance (the caller's snapshots are
        // its own), so the baseline's instance is left unset: the
        // next Do re-captures from the live song — which the caller
        // guarantees is in the after state — and adopts it then.
        _baseline = afterSnap;
        _baselineSong = null;
    }

    /// <summary>Restores the song to the state before the last step. Returns false when nothing to undo.</summary>
    public bool Undo(Song song)
    {
        if (!CanUndo) return false;
        var step = _steps[_index - 1];
        step.Before.RestoreInto(song);
        _index--;
        _baseline = step.Before;
        _baselineSong = song;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Re-applies the last undone step. Returns false when nothing to redo.</summary>
    public bool Redo(Song song)
    {
        if (!CanRedo) return false;
        var step = _steps[_index];
        step.After.RestoreInto(song);
        _index++;
        _baseline = step.After;
        _baselineSong = song;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
