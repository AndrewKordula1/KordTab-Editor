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

// KordTab Editor — the Built-in Synth MIDI output.
//
// An IMidiOut whose destination is the in-process FluidSynth
// (FluidSynthEngine) instead of an external endpoint, so playback
// needs no separately configured synth service — on Linux in
// particular, where the alternative is a FluidSynth server the
// user wires to the ALSA sequencer by hand. It is one more output
// next to the UMP transports and the DryWetMidi fallback, never a
// replacement: it is only used when the user picks it in
// Tools > MIDI Output… (Automatic never selects it).
//
// The synth starts lazily: constructing this output is free, and
// EnsureStarted (called by the main window on Play) loads the
// native library, the SoundFont and the audio driver. Any failure
// lands in LastError as a sentence for the status bar — the output
// simply reports unavailable, exactly like an unplugged device, and
// the external outputs are unaffected.

using System;

namespace KordTab.Midi;

/// <summary>The Built-in Synth output: an <see cref="IMidiOut"/>
/// feeding a <see cref="FluidSynthEngine"/>.</summary>
public sealed class FluidSynthOut : IMidiOut
{
    private readonly FluidSynthEngine _engine = new();
    private bool _disposed;

    /// <summary>Creates the output for the given SoundFont path
    /// (already resolved through <see cref="SoundFontLocator"/>; null
    /// when no font is configured or found — the start then fails
    /// with the "no soundfont" message). Nothing is loaded yet.</summary>
    public FluidSynthOut(string? soundFontPath)
    {
        _engine.SoundFontPath = soundFontPath;
    }

    public string Name => "FluidSynth";

    /// <summary>True once the synth is running. Deliberately a pure
    /// state read (no lazy start): starting opens an audio device,
    /// which only <see cref="EnsureStarted"/> may do.</summary>
    public bool IsAvailable => !_disposed && _engine.IsRunning;

    /// <summary>Why the synth is not running, in user terms; null
    /// when it is running or has not been started yet.</summary>
    public string? LastError => _engine.LastError;

    /// <summary>The audio driver the synth opened ("pulseaudio" /
    /// "alsa"), or null before start.</summary>
    public string? ActiveDriver => _engine.ActiveDriver;

    /// <summary>The SoundFont path the synth will use / is using.</summary>
    public string? SoundFontPath => _engine.SoundFontPath;

    /// <summary>The SoundFont the synth actually has loaded right
    /// now, or null before it has started. The ground truth the
    /// Settings caption and the playback message read — unlike
    /// <see cref="SoundFontPath"/>, which is only what the synth
    /// was asked to use.</summary>
    public string? LoadedFontPath => _engine.LoadedFontPath;

    /// <summary>Starts the synth (library + SoundFont + audio
    /// driver) if it is not already running. Returns IsAvailable;
    /// on failure <see cref="LastError"/> says why.</summary>
    public bool EnsureStarted()
    {
        if (_disposed) return false;
        if (_engine.IsRunning) return true;
        return _engine.Start(withAudioDriver: true);
    }

    /// <summary>Points the synth at a different SoundFont (the
    /// Settings dialog's pick, already resolved). On a running synth
    /// this only marks the swap pending — it is applied by
    /// <see cref="ApplyPendingFontReload"/> at the next playback
    /// start, never mid-stream; a stopped synth uses the pick at
    /// its next start.</summary>
    public void SetSoundFont(string? soundFontPath) => _engine.SoundFontPath = soundFontPath;

    /// <summary>Applies a pending SoundFont swap at a safe point
    /// (see <see cref="FluidSynthEngine.ApplyPendingFontReload"/>).
    /// The main window calls this at playback start, when nothing
    /// is playing, so a font picked in Settings takes effect at the
    /// next Play instead of mid-stream. A no-op when no swap is
    /// pending.</summary>
    public void ApplyPendingFontReload() => _engine.ApplyPendingFontReload();

    public void SendUmp(ReadOnlySpan<uint> words)
    {
        if (!IsAvailable)
            throw new InvalidOperationException(
                _engine.LastError ?? "The built-in synth is not available.");
        _engine.SendUmp(words);
    }

    /// <summary>Best-effort send with a bounded wait for the synth
    /// engine: used by the playback stop path's silence burst, which
    /// must never block indefinitely behind a wedged native call.
    /// Returns false when the packet was skipped.</summary>
    public bool TrySendUmp(ReadOnlySpan<uint> words, int timeoutMs)
    {
        if (!IsAvailable) return false;
        return _engine.TrySendUmp(words, timeoutMs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.Dispose();
    }
}
