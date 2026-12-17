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

// KordTab Editor — the built-in synth engine (FluidSynth, in-process).
//
// Owns one FluidSynth instance: its settings, the loaded SoundFont
// and — in live mode — FluidSynth's own audio driver, which opens
// the sound device itself (PulseAudio first, so PipeWire systems
// work through their pulse compat layer; ALSA as the fallback).
// KordTab therefore never touches audio hardware directly.
//
// Events arrive as the same UMP packets every other output
// receives and are converted with the same UmpToMidi1 translation
// the DryWetMidi fallback uses, so the synth hears exactly the byte
// stream a .mid file would carry: bank selects, program changes,
// CCs, the bend-range RPN sequence (FluidSynth's CC handling
// interprets RPN data entry, pitch-bend sensitivity included) and
// 14-bit channel pitch bends. One difference is made explicit here:
// a program change on the percussion channel selects from the drum
// bank (128) unless a bank select said otherwise — the render path
// emits no bank select for drums, it relies on channel-10
// semantics, so the engine supplies them.
//
// The engine also runs driverless (offline mode): no audio driver
// is created and the caller pulls rendered samples with
// RenderS16. That is how the test probe proves the synth actually
// sounds on a machine with no audio device.

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace KordTab.Midi;

/// <summary>One FluidSynth instance behind a lock: lazy start,
/// SoundFont load/reload, UMP event intake, optional audio driver,
/// offline rendering for tests. All public members are safe to call
/// from any thread; failures are reported through
/// <see cref="LastError"/>, never thrown.</summary>
public sealed class FluidSynthEngine : IDisposable
{
    /// <summary>Render rate of the synth (Hz). Fixed so the offline
    /// renderer and the live driver agree.</summary>
    public const int SampleRate = 44100;

    /// <summary>Audio period size (frames per period) asked of the
    /// audio driver — small, for low latency.</summary>
    public const int AudioPeriodSize = 128;

    /// <summary>Number of audio periods the driver queues.</summary>
    public const int AudioPeriods = 2;

    /// <summary>Drivers tried, in order, when live audio is wanted:
    /// WASAPI, DirectSound, then WinMM on Windows; PulseAudio, then
    /// ALSA elsewhere.</summary>
    private static readonly string[] DriverOrder = OperatingSystem.IsWindows()
        ? new[] { "wasapi", "dsound", "winmm" }
        : new[] { "pulseaudio", "alsa" };

    private readonly object _gate = new();
    private IntPtr _settings;
    private IntPtr _synth;
    private IntPtr _driver;
    private int _sfontId = -1;
    private bool _started;
    private bool _disposed;

    private string? _soundFontPath;   // what the user picked / was resolved
    private string? _loadedFontPath;  // what the synth actually has loaded
    private string? _failedFontPath;  // a reload already failed for this path; don't retry until it changes
    private bool _reloadPending;

    // Per-channel bank select state from the event stream (CC0/CC32).
    private readonly int[] _bankMsb = new int[16];
    private readonly int[] _bankLsb = new int[16];
    private readonly bool[] _bankSet = new bool[16];

    /// <summary>The SoundFont the synth should use. Setting a new
    /// path while the synth is running only marks a swap pending:
    /// the swap itself happens at <see cref="ApplyPendingFontReload"/>'s
    /// safe point, never inside <see cref="SendUmp"/>. Setting it
    /// before <see cref="Start"/> just chooses what gets loaded.</summary>
    public string? SoundFontPath
    {
        // The getters are deliberately lock-free: they are read from
        // UI and stop paths that must never queue behind a long
        // native call holding _gate. Reference
        // reads are atomic; a stale value here is harmless.
        get { return _soundFontPath; }
        set
        {
            lock (_gate)
            {
                if (_soundFontPath == value) return;
                _soundFontPath = value;
                if (_started && value != _loadedFontPath)
                    _reloadPending = true;
            }
        }
    }

    /// <summary>The SoundFont actually loaded right now, or null.</summary>
    public string? LoadedFontPath => _loadedFontPath;

    /// <summary>True once <see cref="Start"/> has fully succeeded
    /// (synth + font, plus the audio driver in live mode).</summary>
    public bool IsRunning => System.Threading.Volatile.Read(ref _started);

    /// <summary>The audio driver in use ("wasapi" / "dsound" / "winmm"
    /// on Windows, "pulseaudio" / "alsa" elsewhere), or null in
    /// offline mode / before start.</summary>
    public string? ActiveDriver { get; private set; }

    /// <summary>Why the last start (or font reload) failed, in user
    /// terms; null when everything is fine. A failed reload keeps the
    /// previous font sounding and reports the problem here.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Creates the synth and loads <see cref="SoundFontPath"/>;
    /// with <paramref name="withAudioDriver"/> it also opens
    /// FluidSynth's audio driver (the platform's list, in
    /// <see cref="DriverOrder"/> order). Returns
    /// false — with <see cref="LastError"/> set — when the library,
    /// the font or the audio output is unavailable. Calling Start on
    /// a running engine just reports its state.
    /// </summary>
    public bool Start(bool withAudioDriver)
    {
        lock (_gate)
        {
            if (_disposed) { LastError = "The built-in synth has been disposed."; return false; }
            if (_started) return true;
            LastError = null;

            if (!FluidSynthNative.IsAvailable)
            {
                LastError = FluidSynthNative.MissingLibraryMessage;
                return false;
            }
            var font = _soundFontPath;
            if (string.IsNullOrWhiteSpace(font))
            {
                LastError = "No soundfont selected — pick one in Tools > Settings…";
                return false;
            }
            if (!File.Exists(font))
            {
                LastError = $"Soundfont not found: {font} — pick one in Tools > Settings…";
                return false;
            }

            _settings = FluidSynthNative.NewSettings();
            if (_settings == IntPtr.Zero)
            {
                LastError = "Built-in Synth could not be initialised (FluidSynth settings failed).";
                return false;
            }
            FluidSynthNative.SettingsSetNum(_settings, "synth.sample-rate", SampleRate);
            FluidSynthNative.SettingsSetInt(_settings, "audio.period-size", AudioPeriodSize);
            FluidSynthNative.SettingsSetInt(_settings, "audio.periods", AudioPeriods);

            _synth = FluidSynthNative.NewSynth(_settings);
            if (_synth == IntPtr.Zero)
            {
                LastError = "Built-in Synth could not be initialised (FluidSynth synth failed).";
                TeardownLocked();
                return false;
            }
            int id = FluidSynthNative.SynthSfLoad(_synth, font, 1);
            if (id < 0)
            {
                LastError = $"FluidSynth could not load the soundfont: {font}";
                TeardownLocked();
                return false;
            }
            _sfontId = id;
            _loadedFontPath = font;
            _failedFontPath = null;
            _reloadPending = false;

            if (withAudioDriver)
            {
                foreach (var driverName in DriverOrder)
                {
                    FluidSynthNative.SettingsSetStr(_settings, "audio.driver", driverName);
                    _driver = FluidSynthNative.NewAudioDriver(_settings, _synth);
                    if (_driver != IntPtr.Zero)
                    {
                        ActiveDriver = driverName;
                        break;
                    }
                }
                if (_driver == IntPtr.Zero)
                {
                    LastError = "Built-in Synth could not open an audio output "
                              + $"(tried the {string.Join(", ", DriverOrder)} drivers).";
                    TeardownLocked();
                    return false;
                }
            }

            _started = true;
            return true;
        }
    }

    /// <summary>Feeds UMP packets to the synth (the same intake
    /// every <see cref="IMidiOut"/> receives). A no-op when the
    /// engine is not running. Never reloads the SoundFont: a pending
    /// swap waits for <see cref="ApplyPendingFontReload"/>, so an
    /// event arriving mid-stream can never trigger a load/unload
    /// under sounding voices.</summary>
    public void SendUmp(ReadOnlySpan<uint> words)
    {
        lock (_gate) SendUmpLocked(words);
    }

    /// <summary>Like <see cref="SendUmp"/>, but gives up after
    /// <paramref name="timeoutMs"/> instead of waiting for the gate
    /// indefinitely. The stop path's silence burst uses this: if the
    /// playback thread is wedged inside a native call holding the
    /// gate, the burst is skipped rather than freezing the caller
    /// forever (the unbounded lock wait after Stop's
    /// bounded task wait was the strongest stop-freeze candidate).
    /// Returns false when the packet was not sent.</summary>
    public bool TrySendUmp(ReadOnlySpan<uint> words, int timeoutMs)
    {
        if (!System.Threading.Monitor.TryEnter(_gate, timeoutMs)) return false;
        try { SendUmpLocked(words); return true; }
        finally { System.Threading.Monitor.Exit(_gate); }
    }

    /// <summary>Total UMP messages the MIDI 1.0 conversion dropped
    /// across all sends (messages with no 1.0 equivalent). Always 0
    /// for the current renderer; kept visible so a future renderer
    /// change can't start dropping silently.</summary>
    public long UmpDroppedCount { get; private set; }

    private void SendUmpLocked(ReadOnlySpan<uint> words)
    {
        {
            if (!_started || _synth == IntPtr.Zero) return;
            var bytes = UmpToMidi1.ToBytes(words);
            UmpDroppedCount += UmpToMidi1.DroppedCount;
            int i = 0;
            while (i < bytes.Length)
            {
                byte status = bytes[i];
                if (status < 0x80) { i++; continue; } // stray data byte; resync
                int high = status >> 4;
                int channel = status & 0x0F;
                switch (high)
                {
                    case 0x8: // Note Off
                        if (i + 2 >= bytes.Length) return;
                        FluidSynthNative.SynthNoteOff(_synth, channel, bytes[i + 1]);
                        i += 3;
                        break;
                    case 0x9: // Note On (velocity 0 = Note Off)
                        if (i + 2 >= bytes.Length) return;
                        if (bytes[i + 2] == 0)
                            FluidSynthNative.SynthNoteOff(_synth, channel, bytes[i + 1]);
                        else
                            FluidSynthNative.SynthNoteOn(_synth, channel, bytes[i + 1], bytes[i + 2]);
                        i += 3;
                        break;
                    case 0xB: // Control Change
                        if (i + 2 >= bytes.Length) return;
                        if (bytes[i + 1] == 0) { _bankMsb[channel] = bytes[i + 2]; _bankSet[channel] = true; }
                        else if (bytes[i + 1] == 32) { _bankLsb[channel] = bytes[i + 2]; _bankSet[channel] = true; }
                        FluidSynthNative.SynthCc(_synth, channel, bytes[i + 1], bytes[i + 2]);
                        i += 3;
                        break;
                    case 0xC: // Program Change (bank from the stream, else channel semantics)
                        if (i + 1 >= bytes.Length) return;
                        ProgramSelectLocked(channel, bytes[i + 1]);
                        i += 2;
                        break;
                    case 0xE: // Pitch Bend (14-bit, centre 8192)
                        if (i + 2 >= bytes.Length) return;
                        FluidSynthNative.SynthPitchBend(_synth, channel, (bytes[i + 2] << 7) | bytes[i + 1]);
                        i += 3;
                        break;
                    case 0xA: // Poly pressure: never emitted by the render path; skip.
                        if (i + 2 >= bytes.Length) return;
                        i += 3;
                        break;
                    case 0xD: // Channel pressure: never emitted by the render path; skip.
                        if (i + 1 >= bytes.Length) return;
                        i += 2;
                        break;
                    default: // System messages: not produced for channel output; skip the byte.
                        i++;
                        break;
                }
            }
        }
    }

    /// <summary>Selects a program on a channel: the bank comes from
    /// the stream's bank selects when any were seen, else from the
    /// channel's role — bank 128 (drums) on the percussion channel,
    /// bank 0 elsewhere.</summary>
    private void ProgramSelectLocked(int channel, int program)
    {
        int bank = _bankSet[channel]
            ? (_bankMsb[channel] << 7) | _bankLsb[channel]
            : channel == SongToMidi.PercussionChannel ? 128 : 0;
        if (FluidSynthNative.SynthProgramSelect(_synth, channel, _sfontId, bank, program) < 0)
        {
            // The fallback drops the bank (possibly the wrong
            // instrument); like every other failure in this class it
            // is reported, not silent.
            LastError = $"FluidSynth could not select bank {bank} program {program} on channel {channel + 1}; "
                + "used a plain program change instead (the instrument may differ).";
            FluidSynthNative.SynthProgramChange(_synth, channel, program);
        }
    }

    /// <summary>
    /// Applies a pending SoundFont swap. This is the ONLY place a
    /// reload may run, and callers must invoke it at a safe point —
    /// when nothing is playing (the main window calls it at playback
    /// start, after any previous run was stopped). A no-op when no
    /// swap is pending, the engine is not running, or it has been
    /// disposed.
    /// </summary>
    public void ApplyPendingFontReload()
    {
        lock (_gate)
        {
            if (_disposed || !_started || _synth == IntPtr.Zero) return;
            if (!_reloadPending) return;
            TryReloadFontLocked();
        }
    }

    /// <summary>Swaps the loaded SoundFont for <see cref="SoundFontPath"/>.
    /// Every channel is silenced first, so no voice is still sounding
    /// the old font when it is unloaded; the new font is then loaded,
    /// and only on success is the old one unloaded, so a bad path
    /// never costs a working synth its font — the failure is
    /// reported in <see cref="LastError"/> instead, and the early-out
    /// paths above change nothing audible.</summary>
    private void TryReloadFontLocked()
    {
        _reloadPending = false;
        var font = _soundFontPath;
        if (font == null || font == _loadedFontPath) return;
        if (font == _failedFontPath) return;
        if (!File.Exists(font))
        {
            _failedFontPath = font;
            LastError = $"Soundfont not found: {font} — still using {Path.GetFileName(_loadedFontPath)}.";
            return;
        }
        // Silence first: the old font is about to be unloaded, and
        // no voice may still be sounding it when that happens —
        // FluidSynth does not guarantee an unload safe under live
        // voices.
        for (int channel = 0; channel < 16; channel++)
            FluidSynthNative.SynthAllSoundsOff(_synth, channel);
        int id = FluidSynthNative.SynthSfLoad(_synth, font, 1);
        if (id < 0)
        {
            _failedFontPath = font;
            LastError = $"FluidSynth could not load the soundfont: {font} — still using {Path.GetFileName(_loadedFontPath)}.";
            return;
        }
        if (_sfontId >= 0)
            FluidSynthNative.SynthSfUnload(_synth, _sfontId, 0);
        _sfontId = id;
        _loadedFontPath = font;
        _failedFontPath = null;
        LastError = null;
        // Bank state was tracked against the old font's program map;
        // the next run's channel setup re-selects every program.
        Array.Clear(_bankSet, 0, _bankSet.Length);
    }

    /// <summary>Silences every channel at once (All Sounds Off).
    /// PlaybackService already sends CC 120/123 per channel on stop;
    /// this is the engine's own guarantee for teardown, kept for
    /// callers that shut the synth down directly.</summary>
    public void Silence()
    {
        lock (_gate)
        {
            if (!_started || _synth == IntPtr.Zero) return;
            for (int channel = 0; channel < 16; channel++)
                FluidSynthNative.SynthAllSoundsOff(_synth, channel);
        }
    }

    /// <summary>
    /// Offline mode only: renders <paramref name="frames"/> frames
    /// into <paramref name="interleaved"/> (stereo, L/R interleaved)
    /// and returns the frames rendered (0 when a live audio driver
    /// owns rendering, or the engine is not running).
    /// </summary>
    public int RenderS16(short[] interleaved, int frames)
    {
        ArgumentNullException.ThrowIfNull(interleaved);
        if (frames < 0 || interleaved.Length < frames * 2)
            throw new ArgumentOutOfRangeException(nameof(frames));
        lock (_gate)
        {
            if (!_started || _synth == IntPtr.Zero || _driver != IntPtr.Zero) return 0;
            var handle = GCHandle.Alloc(interleaved, GCHandleType.Pinned);
            try
            {
                IntPtr basePtr = handle.AddrOfPinnedObject();
                int rc = FluidSynthNative.SynthWriteS16(_synth, frames, basePtr, 0, 2, basePtr, 1, 2);
                return rc == 0 ? frames : 0;
            }
            finally { handle.Free(); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_started && _synth != IntPtr.Zero)
            {
                for (int channel = 0; channel < 16; channel++)
                    FluidSynthNative.SynthAllSoundsOff(_synth, channel);
            }
            TeardownLocked();
        }
    }

    /// <summary>Deletes driver, synth and settings (in that order)
    /// and resets the start state. Caller holds the lock.</summary>
    private void TeardownLocked()
    {
        if (_driver != IntPtr.Zero) { FluidSynthNative.DeleteAudioDriver(_driver); _driver = IntPtr.Zero; }
        if (_synth != IntPtr.Zero) { FluidSynthNative.DeleteSynth(_synth); _synth = IntPtr.Zero; }
        if (_settings != IntPtr.Zero) { FluidSynthNative.DeleteSettings(_settings); _settings = IntPtr.Zero; }
        _sfontId = -1;
        _started = false;
        ActiveDriver = null;
        _loadedFontPath = null;
    }
}
