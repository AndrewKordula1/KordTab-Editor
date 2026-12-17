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

// KordTab Editor — automatic key detection for the Scale highlight.
//
// Builds a duration-weighted pitch-class histogram from every note
// in the song and correlates it (Pearson) against the
// Krumhansl-Kessler major and minor key profiles for all 24 keys;
// the best correlation wins. Four modal candidates (Dorian,
// Mixolydian, Lydian, Phrygian) are evaluated as well, with profiles
// derived by rotating the major profile (see ModalProfile), but a
// modal result is returned ONLY when it beats the best major/minor
// correlation by a clear margin (ModalMargin) — plainly major or
// minor songs keep their existing answers. Drumkit tracks are
// excluded (their "pitches" are GM drum numbers, not notes), rests
// contribute nothing, and a tied note counts with its own duration —
// it extends the sounding length of its pitch, which is what the
// histogram measures. Detection only ever PROPOSES a key for the
// Scale dialog; it never touches any measure's key signature.

using System;

namespace KordTab.Models;

/// <summary>The modes detection distinguishes: major (Ionian) and
/// natural minor (Aeolian) from the Krumhansl profiles, plus the
/// four rotated-profile modes.</summary>
public enum KeyMode { Major, Minor, Dorian, Mixolydian, Lydian, Phrygian }

/// <summary>How confident a detection is: a clear winner with a
/// strong correlation is Strong; anything else (a close race, a
/// weak correlation, very little material) is a Weak best guess.</summary>
public enum KeyStrength { Weak, Strong }

/// <summary>The result of <see cref="KeyDetection.Detect"/>.</summary>
/// <param name="TonicPitchClass">Pitch class of the tonic, 0 (C) – 11 (B).</param>
/// <param name="Mode">The winning mode (major, natural minor, or a mode).</param>
/// <param name="Correlation">The winning Pearson correlation, -1 – 1.</param>
/// <param name="Strength">Strong / Weak confidence.</param>
public sealed record DetectedKey(int TonicPitchClass, KeyMode Mode, double Correlation, KeyStrength Strength)
{
    public bool IsMinor => Mode == KeyMode.Minor;
}

public static class KeyDetection
{
    // Krumhansl & Kessler (1982) key profiles, anchored on C: the
    // perceived stability of each pitch class in a major / minor key.
    private static readonly double[] MajorProfile =
        { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
    private static readonly double[] MinorProfile =
        { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };

    // Modal profiles, derived by ROTATING the Krumhansl profiles:
    // the parent profile's seven scale-degree stability values,
    // taken in degree order, are dealt onto the mode's scale degrees
    // in semitone order, and its five chromatic values onto the
    // mode's remaining pitch classes in order. Major-family modes
    // (Lydian, Mixolydian — major third) rotate the MAJOR profile;
    // minor-family modes (Dorian, Phrygian — minor third) rotate
    // the MINOR profile. (A plain cyclic shift of a profile array
    // would just reproduce the parent key's profile — same key
    // signature, same vector — which could never distinguish a mode
    // from its parent; dealing the degree values onto the mode's
    // own degrees is what gives the mode's tonic the tonic stability
    // and its characteristic degrees, like Dorian's raised 6th,
    // their proper weight.) Deriving from the family profile also
    // means a mode differs from its parent ONLY at the pitch classes
    // where their scales actually differ, so a song that never
    // sounds the characteristic degree (an E-minor riff with no F
    // or F#, say) ties its parent exactly and keeps the parent
    // answer under the margin rule below, instead of flipping to a
    // mode on absent-note artefacts.
    private static readonly double[] DorianProfile = ModalProfile(MinorProfile, new[] { 0, 2, 3, 5, 7, 8, 10 }, new[] { 0, 2, 3, 5, 7, 9, 10 });
    private static readonly double[] PhrygianProfile = ModalProfile(MinorProfile, new[] { 0, 2, 3, 5, 7, 8, 10 }, new[] { 0, 1, 3, 5, 7, 8, 10 });
    private static readonly double[] MixolydianProfile = ModalProfile(MajorProfile, new[] { 0, 2, 4, 5, 7, 9, 11 }, new[] { 0, 2, 4, 5, 7, 9, 10 });
    private static readonly double[] LydianProfile = ModalProfile(MajorProfile, new[] { 0, 2, 4, 5, 7, 9, 11 }, new[] { 0, 2, 4, 6, 7, 9, 11 });

    private static double[] ModalProfile(double[] parentProfile, int[] parentSemitones, int[] modeSemitones)
    {
        var parentDegrees = new System.Collections.Generic.HashSet<int>(parentSemitones);
        var degreeValues = new System.Collections.Generic.List<double>();
        var chromaticValues = new System.Collections.Generic.List<double>();
        for (int i = 0; i < 12; i++)
            (parentDegrees.Contains(i) ? degreeValues : chromaticValues).Add(parentProfile[i]);
        var modeDegrees = new System.Collections.Generic.HashSet<int>(modeSemitones);
        var profile = new double[12];
        int d = 0, c = 0;
        for (int i = 0; i < 12; i++)
            profile[i] = modeDegrees.Contains(i) ? degreeValues[d++] : chromaticValues[c++];
        return profile;
    }

    /// <summary>How far a modal candidate must beat the best
    /// major/minor correlation before a modal result is returned.
    /// Below this margin the answer stays major/minor, so songs that
    /// are plainly in a major or minor key never flip to a mode on a
    /// near-tie.</summary>
    private const double ModalMargin = 0.03;

    /// <summary>Detects the song's most likely key, or null when the
    /// song has no pitched notes at all (empty, rests only, or drums
    /// only) — the caller shows a "not enough notes" message then.</summary>
    public static DetectedKey? Detect(Song? song)
    {
        if (song == null) return null;

        var histogram = new double[12];
        int noteCount = 0;
        foreach (var track in song.Tracks)
        {
            if (track.IsPercussion()) continue;
            foreach (var measure in track.Measures)
            {
                foreach (var beat in measure.Beats)
                {
                    foreach (var voice in beat.Voices)
                    {
                        if (voice == null || voice.IsRestVoice) continue;
                        long weight = voice.Duration.GetTime();
                        if (weight <= 0) weight = Duration.QuarterTime;
                        foreach (var note in voice.Notes)
                        {
                            if (note.Effect.DeadNote) continue; // a muted hit has no pitch
                            int pitch = note.MidiPitch;
                            if (pitch < 0 || pitch > 127) continue;
                            histogram[pitch % 12] += weight;
                            noteCount++;
                        }
                    }
                }
            }
        }
        if (noteCount == 0) return null;

        double best = double.NegativeInfinity, second = double.NegativeInfinity;
        int bestTonic = 0;
        var bestMode = KeyMode.Major;
        for (int tonic = 0; tonic < 12; tonic++)
        {
            foreach (var (profile, mode) in new[] { (MajorProfile, KeyMode.Major), (MinorProfile, KeyMode.Minor) })
            {
                double r = Correlation(histogram, profile, tonic);
                if (r > best) { second = best; best = r; bestTonic = tonic; bestMode = mode; }
                else if (r > second) { second = r; }
            }
        }
        if (double.IsNegativeInfinity(best))
        {
            // Degenerate histogram (e.g. perfectly uniform): fall back
            // to the heaviest pitch class as a major tonic, Weak.
            int heaviest = 0;
            for (int i = 1; i < 12; i++)
                if (histogram[i] > histogram[heaviest]) heaviest = i;
            return new DetectedKey(heaviest, KeyMode.Major, 0, KeyStrength.Weak);
        }

        // Strong needs a high absolute correlation, a clear margin
        // over the runner-up, and enough notes to mean something;
        // very short songs still get their best guess, marked Weak.
        var strength = best >= 0.80 && best - second >= 0.05 && noteCount >= 8
            ? KeyStrength.Strong
            : KeyStrength.Weak;

        // Modal candidates: evaluated separately so the major/minor
        // race above (winner, runner-up, strength) is untouched. A
        // mode is returned only when it beats the major/minor winner
        // by ModalMargin or more; its strength uses the same bar,
        // measured against the major/minor winner it displaced.
        double modalBest = double.NegativeInfinity;
        int modalTonic = 0;
        var modalMode = KeyMode.Dorian;
        foreach (var (profile, mode) in new[]
        {
            (DorianProfile, KeyMode.Dorian),
            (MixolydianProfile, KeyMode.Mixolydian),
            (LydianProfile, KeyMode.Lydian),
            (PhrygianProfile, KeyMode.Phrygian),
        })
        {
            for (int tonic = 0; tonic < 12; tonic++)
            {
                double r = Correlation(histogram, profile, tonic);
                if (r > modalBest) { modalBest = r; modalTonic = tonic; modalMode = mode; }
            }
        }
        if (modalBest - best >= ModalMargin)
        {
            var modalStrength = modalBest >= 0.80 && modalBest - best >= 0.05 && noteCount >= 8
                ? KeyStrength.Strong
                : KeyStrength.Weak;
            return new DetectedKey(modalTonic, modalMode, modalBest, modalStrength);
        }
        return new DetectedKey(bestTonic, bestMode, best, strength);
    }

    /// <summary>Pearson correlation between the histogram and the
    /// profile rotated so profile[0] sits on the candidate tonic.</summary>
    private static double Correlation(double[] histogram, double[] profile, int tonic)
    {
        double meanH = 0, meanP = 0;
        for (int i = 0; i < 12; i++) { meanH += histogram[i]; meanP += profile[i]; }
        meanH /= 12; meanP /= 12;
        double num = 0, denH = 0, denP = 0;
        for (int i = 0; i < 12; i++)
        {
            double dh = histogram[i] - meanH;
            double dp = profile[(i - tonic + 12) % 12] - meanP;
            num += dh * dp;
            denH += dh * dh;
            denP += dp * dp;
        }
        if (denH <= 0 || denP <= 0) return 0;
        return num / Math.Sqrt(denH * denP);
    }
}
