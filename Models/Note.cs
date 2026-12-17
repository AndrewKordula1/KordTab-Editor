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

// KordTab Editor — note model and note effects.
//
// Note.value is the FRET, not a MIDI pitch (0 = open string).
// Pitch is derived: track string open value + fret (+ track offset for playback).
// The mutual-exclusion rules in NoteEffect's setters are load-bearing —
// importers rely on them.

using System;
using System.Collections.Generic;

namespace KordTab.Models;

/// <summary>One bend/tremolo-bar point: position 0-12 (twelfths of the note
/// duration), value in quarter-tones (bend) / semitones (tremolo bar).</summary>
public class EffectPoint
{
    public int Position { get; set; }
    public int Value { get; set; }
    public EffectPoint() { }
    public EffectPoint(int position, int value) { Position = position; Value = value; }
    public EffectPoint Clone() => new(Position, Value);
}

/// <summary>Bend effect: point values are in
/// quarter-tones (4 = a full whole-step bend, max 12 = 3 tones;
/// SemitoneLength constant is historical and does NOT make the unit a
/// semitone). UpdateMovements() is deferred — only the UI's bend
/// shape display needs it.</summary>
public class EffectBend
{
    public const int MaxPositionLength = 12;
    public const int MaxValueLength = 12;
    public const int SemitoneLength = 1;

    public List<EffectPoint> Points { get; } = new();

    public void AddPoint(int position, int value) => Points.Add(new EffectPoint(position, value));
    public long GetTime(Duration duration, int position) => duration.GetTime() * position / MaxPositionLength;
    public EffectBend Clone()
    {
        var copy = new EffectBend();
        foreach (var p in Points) copy.Points.Add(p.Clone());
        return copy;
    }
}

/// <summary>Whammy-bar effect: value in semitones,
/// usually negative (dive).</summary>
public class EffectTremoloBar
{
    public const int MaxPositionLength = 12;
    public const int MaxValueLength = 12;

    public List<EffectPoint> Points { get; } = new();

    public void AddPoint(int position, int value) => Points.Add(new EffectPoint(position, value));
    public EffectTremoloBar Clone()
    {
        var copy = new EffectTremoloBar();
        foreach (var p in Points) copy.Points.Add(p.Clone());
        return copy;
    }
}

/// <summary>Harmonic..</summary>
public class EffectHarmonic
{
    public const string KeyNatural = "N.H";
    public const string KeyArtificial = "A.H";
    public const string KeyTapped = "T.H";
    public const string KeyPinch = "P.H";
    public const string KeySemi = "S.H";
    public const int TypeNatural = 1;
    public const int TypeArtificial = 2;
    public const int TypeTapped = 3;
    public const int TypePinch = 4;
    public const int TypeSemi = 5;
    // Pairs: tapped fret offset from the note fret, sounding pitch offset.
    public static readonly int[][] NaturalFrequencies =
    {
        new[] { 12, 12 }, new[] { 9, 28 }, new[] { 5, 24 },
        new[] { 7, 19 }, new[] { 4, 28 }, new[] { 3, 31 },
    };

    public int Type { get; set; } = TypeNatural;
    public int Data { get; set; } // artificial = fret offset; tapped = index into NaturalFrequencies

    public bool IsNatural => Type == TypeNatural;
    public bool IsArtificial => Type == TypeArtificial;
    public bool IsTapped => Type == TypeTapped;
    public bool IsPinch => Type == TypePinch;
    public bool IsSemi => Type == TypeSemi;

    public string Key => Type switch
    {
        TypeNatural => KeyNatural,
        TypeArtificial => KeyArtificial,
        TypeTapped => KeyTapped,
        TypePinch => KeyPinch,
        TypeSemi => KeySemi,
        _ => KeyNatural,
    };

    public static int TypeFromKey(string key) => key switch
    {
        KeyNatural => TypeNatural,
        KeyArtificial => TypeArtificial,
        KeyTapped => TypeTapped,
        KeyPinch => TypePinch,
        KeySemi => TypeSemi,
        _ => TypeNatural,
    };

    public EffectHarmonic Clone() => new() { Type = Type, Data = Data };
}

/// <summary>Grace note. Duration is NOT a Duration
/// value: 1 = 64th, 2 = 32nd, 3 = 16th. Transition: 0 none, 1 slide, 2 bend, 3 hammer.</summary>
public class EffectGrace
{
    public const int DurationSixtyFourth = 1;
    public const int DurationThirtySecond = 2;
    public const int DurationSixteenth = 3;
    public const int TransitionNone = 0;
    public const int TransitionSlide = 1;
    public const int TransitionBend = 2;
    public const int TransitionHammer = 3;

    public int Fret { get; set; }
    public int Duration { get; set; } = DurationSixteenth; // 1/2/3 as above
    public int Dynamic { get; set; } = Velocities.Default;
    public int Transition { get; set; } = TransitionNone;
    public bool OnBeat { get; set; }
    public bool Dead { get; set; }

 /// <summary>Grace duration as a Duration value (16/32/64).</summary>
    public int DurationValue => Duration switch
    {
        DurationSixtyFourth => Models.Duration.SixtyFourth,
        DurationThirtySecond => Models.Duration.ThirtySecond,
        _ => Models.Duration.Sixteenth,
    };

    public static int DurationFromValue(int durationValue) => durationValue switch
    {
        Models.Duration.SixtyFourth => DurationSixtyFourth,
        Models.Duration.ThirtySecond => DurationThirtySecond,
        _ => DurationSixteenth,
    };

    public long GetDurationTime() => new Models.Duration { Value = DurationValue }.GetTime();
    public EffectGrace Clone() => new()
    {
        Fret = Fret, Duration = Duration, Dynamic = Dynamic,
        Transition = Transition, OnBeat = OnBeat, Dead = Dead,
    };
}

/// <summary>Trill: fret trilled to, duration (only its value is used).</summary>
public class EffectTrill
{
    public int Fret { get; set; }
    public Duration Duration { get; set; } = new() { Value = Duration.Sixteenth };
    public EffectTrill Clone() => new() { Fret = Fret, Duration = Duration.Clone() };
}

/// <summary>Tremolo picking: duration (only its value is used).</summary>
public class EffectTremoloPicking
{
    public Duration Duration { get; set; } = new() { Value = Duration.Eighth };
    public EffectTremoloPicking Clone() => new() { Duration = Duration.Clone() };
}

/// <summary>Note effect: a bag of optional sub-effects plus boolean
/// flags, including the mutual-exclusion rules
/// enforced in the setters. Presence of a sub-object = effect is on.</summary>
public class NoteEffect
{
    private EffectBend? _bend;
    private EffectTremoloBar? _tremoloBar;
    private EffectHarmonic? _harmonic;
    private EffectGrace? _grace;
    private EffectTrill? _trill;
    private EffectTremoloPicking? _tremoloPicking;
    private bool _vibrato, _deadNote, _slide, _hammer, _ghostNote;
    private bool _accentuatedNote, _heavyAccentuatedNote, _palmMute, _staccato;
    private bool _tapping, _slapping, _popping, _fadeIn, _letRing;

    public bool IsBend => _bend != null && _bend.Points.Count > 0;
    public EffectBend? Bend
    {
        get => _bend;
        set
        {
            _bend = value;
            if (IsBend) { _trill = null; _deadNote = false; _slide = false; _hammer = false; _tremoloBar = null; _tremoloPicking = null; }
        }
    }

    public bool IsTremoloBar => _tremoloBar != null;
    public EffectTremoloBar? TremoloBar
    {
        get => _tremoloBar;
        set
        {
            _tremoloBar = value;
            if (IsTremoloBar) { _bend = null; _trill = null; _deadNote = false; _slide = false; _hammer = false; _tremoloPicking = null; }
        }
    }

    public bool IsHarmonic => _harmonic != null;
    public EffectHarmonic? Harmonic { get => _harmonic; set => _harmonic = value; }

    public bool IsGrace => _grace != null;
    public EffectGrace? Grace { get => _grace; set => _grace = value; }

    public bool IsTrill => _trill != null;
    public EffectTrill? Trill
    {
        get => _trill;
        set
        {
            _trill = value;
            if (IsTrill) { _bend = null; _tremoloBar = null; _tremoloPicking = null; _slide = false; _hammer = false; _deadNote = false; _vibrato = false; }
        }
    }

    public bool IsTremoloPicking => _tremoloPicking != null;
    public EffectTremoloPicking? TremoloPicking
    {
        get => _tremoloPicking;
        set
        {
            _tremoloPicking = value;
            if (IsTremoloPicking) { _trill = null; _bend = null; _tremoloBar = null; _slide = false; _hammer = false; _deadNote = false; _vibrato = false; }
        }
    }

    public bool Vibrato
    {
        get => _vibrato;
        set { _vibrato = value; if (_vibrato) { _trill = null; _tremoloPicking = null; } }
    }

    public bool DeadNote
    {
        get => _deadNote;
        set { _deadNote = value; if (_deadNote) { _bend = null; _trill = null; _slide = false; _hammer = false; _tremoloBar = null; _tremoloPicking = null; } }
    }

    public bool Slide
    {
        get => _slide;
        set { _slide = value; if (_slide) { _trill = null; _bend = null; _deadNote = false; _hammer = false; _tremoloBar = null; _tremoloPicking = null; } }
    }

    public bool Hammer
    {
        get => _hammer;
        set { _hammer = value; if (_hammer) { _trill = null; _bend = null; _deadNote = false; _slide = false; _tremoloBar = null; _tremoloPicking = null; } }
    }

    public bool GhostNote
    {
        get => _ghostNote;
        set { _ghostNote = value; if (_ghostNote) { _accentuatedNote = false; _heavyAccentuatedNote = false; } }
    }

    public bool AccentuatedNote
    {
        get => _accentuatedNote;
        set { _accentuatedNote = value; if (_accentuatedNote) { _ghostNote = false; _heavyAccentuatedNote = false; } }
    }

    public bool HeavyAccentuatedNote
    {
        get => _heavyAccentuatedNote;
        set { _heavyAccentuatedNote = value; if (_heavyAccentuatedNote) { _ghostNote = false; _accentuatedNote = false; } }
    }

    public bool PalmMute
    {
        get => _palmMute;
        set { _palmMute = value; if (_palmMute) { _staccato = false; _letRing = false; } }
    }

    public bool Staccato
    {
        get => _staccato;
        set { _staccato = value; if (_staccato) { _palmMute = false; _letRing = false; } }
    }

    public bool LetRing
    {
        get => _letRing;
        set { _letRing = value; if (_letRing) { _staccato = false; _palmMute = false; } }
    }

    public bool Tapping
    {
        get => _tapping;
        set { _tapping = value; if (_tapping) { _slapping = false; _popping = false; } }
    }

    public bool Slapping
    {
        get => _slapping;
        set { _slapping = value; if (_slapping) { _tapping = false; _popping = false; } }
    }

    public bool Popping
    {
        get => _popping;
        set { _popping = value; if (_popping) { _tapping = false; _slapping = false; } }
    }

    public bool FadeIn { get => _fadeIn; set => _fadeIn = value; }

 /// <summary>Clone, in the same setter order as NoteEffect.clone():
    /// flags first (vibrato, deadNote, slide, hammer, ...), then the object effects.</summary>
    public NoteEffect Clone()
    {
        var copy = new NoteEffect();
        copy.Vibrato = Vibrato;
        copy.DeadNote = DeadNote;
        copy.Slide = Slide;
        copy.Hammer = Hammer;
        copy.GhostNote = GhostNote;
        copy.AccentuatedNote = AccentuatedNote;
        copy.HeavyAccentuatedNote = HeavyAccentuatedNote;
        copy.PalmMute = PalmMute;
        copy.LetRing = LetRing;
        copy.Staccato = Staccato;
        copy.Tapping = Tapping;
        copy.Slapping = Slapping;
        copy.Popping = Popping;
        copy.FadeIn = FadeIn;
        copy.Bend = IsBend ? _bend!.Clone() : null;
        copy.TremoloBar = IsTremoloBar ? _tremoloBar!.Clone() : null;
        copy.Harmonic = IsHarmonic ? _harmonic!.Clone() : null;
        copy.Grace = IsGrace ? _grace!.Clone() : null;
        copy.Trill = IsTrill ? _trill!.Clone() : null;
        copy.TremoloPicking = IsTremoloPicking ? _tremoloPicking!.Clone() : null;
        return copy;
    }
}

/// <summary>Named dynamic levels (ppp-fff) over <see cref="Velocities"/>.
/// Dynamics are just velocities in steps of 16 from 15 (ppp) to 127 (fff);
/// <see cref="NameFor"/> / <see cref="FromName"/> map the standard names.</summary>
public static class Dynamics
{
    public const int Pianississimo = Velocities.PianoPianissimo; // ppp = 15
    public const int Pianissimo = Velocities.Pianissimo;         // pp  = 31
    public const int Piano = Velocities.Piano;                   // p   = 47
    public const int MezzoPiano = Velocities.MezzoPiano;         // mp  = 63
    public const int MezzoForte = Velocities.MezzoForte;         // mf  = 79
    public const int Forte = Velocities.Forte;                   // f   = 95 (the default)
    public const int Fortissimo = Velocities.Fortissimo;         // ff  = 111
    public const int ForteFortissimo = Velocities.ForteFortissimo; // fff = 127

    public static readonly (string Name, int Velocity)[] Levels =
    {
        ("ppp", Pianississimo), ("pp", Pianissimo), ("p", Piano),
        ("mp", MezzoPiano), ("mf", MezzoForte), ("f", Forte),
        ("ff", Fortissimo), ("fff", ForteFortissimo),
    };

    /// <summary>Nearest standard dynamic name for a velocity (ties round up).</summary>
    public static string NameFor(int velocity)
    {
        string best = "f";
        int bestDiff = int.MaxValue;
        foreach (var (name, value) in Levels)
        {
            int diff = Math.Abs(value - velocity);
            if (diff < bestDiff) { bestDiff = diff; best = name; }
        }
        return best;
    }

    /// <summary>Velocity for a standard dynamic name ("ppp".."fff"); null if unknown.</summary>
    public static int? FromName(string name)
    {
        if (name == null) return null;
        foreach (var (levelName, value) in Levels)
            if (string.Equals(levelName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                return value;
        return null;
    }
}

/// <summary>A note.
/// <see cref="Value"/> is the FRET (0 = open string), not a MIDI pitch.
/// <see cref="String"/> is the 1-based string number (1 = highest pitch).</summary>
public class Note
{
    public int Value { get; set; } // fret
    /// <summary>Alias for <see cref="Value"/> (the original stub used Fret).</summary>
    public int Fret { get => Value; set => Value = value; }
    public int Velocity { get; set; } = Velocities.Default;
    public int String { get; set; } = 1; // 1-based
    public bool TiedNote { get; set; }
    public NoteEffect Effect { get; set; } = new();
    public Voice? Voice { get; set; }
    public bool AltEnharmonic { get; set; }

    /// <summary>Derived MIDI pitch: open-string value + fret (+ track offset
    /// for playback). -1 if the track/string cannot be resolved.</summary>
    public int MidiPitch
    {
        get
        {
            var track = Voice?.Beat?.Measure?.Track;
            var str = track?.GetString(String);
            return str == null ? -1 : str.Value + Value;
        }
    }

    public int PlaybackPitch
    {
        get
        {
            int pitch = MidiPitch;
            var track = Voice?.Beat?.Measure?.Track;
            return pitch < 0 ? pitch : pitch + (track?.Offset ?? 0);
        }
    }

    public Note Clone()
    {
        return new Note
        {
            Value = Value, Velocity = Velocity, String = String,
            TiedNote = TiedNote, Effect = Effect.Clone(), AltEnharmonic = AltEnharmonic,
        };
    }
}
