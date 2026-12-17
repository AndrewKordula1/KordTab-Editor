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

// KordTab Editor — PowerTab track synchronizer.
// Unfolds repeats, alternative endings and navigation directions
// (D.C. / D.S. / Fine / To Coda / ...) into a linear sequence of sections,
// so both tracks end up with the same measure layout.
//
// Consequence, by design (same as the reference): the repeated music is
// present in the imported Song as extra measures, so the Song's measure
// headers do NOT carry RepeatOpen/RepeatClose for PowerTab repeats —
// setting them as well would repeat the music twice on playback.
// Alternative endings are resolved here too: only the ending valid for
// the current repeat pass is kept.

using System.Collections.Generic;

namespace KordTab.FileFormats;

/// <summary>Unfolds a parsed PtSong's repeats/directions into a linear song.</summary>
public static class PtSongSynchronizer
{
    public static void SynchronizeTracks(PtSong src, PtSong dst)
    {
        src.Info.CopyTo(dst.Info);
        SynchronizeTrack(src.Track1, dst.Track1);
        SynchronizeTrack(src.Track2, dst.Track2);
    }

    private static void SynchronizeTrack(PtTrack src, PtTrack dst)
    {
        ApplyRepeats(src, dst, new PtIndex(0, 0, 0), new SyncData(), new List<PtDirection>());
        foreach (var info in src.Infos)
            dst.Infos.Add(info.Clone());
    }

    private static void ApplyRepeats(PtTrack src, PtTrack dst, PtIndex index, SyncData rd, List<PtDirection> useds)
    {
        for (int s = index.S; s < src.Sections.Count; s++)
        {
            var srcSection = src.Sections[s];
            srcSection.Sort();

            var dstSection = new PtSection(srcSection.Number);
            dstSection.Staffs = srcSection.Staffs;
            dst.Sections.Add(dstSection);

            for (int p = s == index.S ? index.P : 0; p < srcSection.Positions.Count; p++)
            {
                var srcPosition = srcSection.Positions[p];
                srcPosition.Sort();

                var dstPosition = new PtPosition(srcPosition.Position);
                dstSection.Positions.Add(dstPosition);

                for (int c = s == index.S && p == index.P ? index.C : 0; c < srcPosition.Components.Count; c++)
                {
                    var component = srcPosition.Components[c];

                    if (!rd.Skip)
                        dstPosition.AddComponent(component.Clone());

                    if (component is PtBar bar)
                    {
                        if (bar.RepeatClose > 0 && rd.RepeatStart != null)
                        {
                            rd.RepeatNumber++;
                            rd.RepeatInProgress = true;
                            rd.RepeatAlternative = false;
                            rd.Skip = false;

                            if (rd.RepeatNumber < bar.RepeatClose)
                            {
                                ApplyRepeats(src, dst, rd.RepeatStart, rd, useds);
                                return;
                            }

                            rd.RepeatStart = null;
                            rd.RepeatNumber = 0;
                        }
                        if (bar.RepeatStart)
                        {
                            rd.RepeatStart = new PtIndex(s, p, c);
                            if (!rd.RepeatInProgress)
                                rd.RepeatNumber = 0;
                            rd.RepeatInProgress = false;
                        }
                    }
                    else if (component is PtSymbol symbol)
                    {
                        rd.Skip = false;

                        if (!rd.RepeatAlternative && (symbol.EndNumber & 1) != 0)
                        {
                            bool validEnding = (symbol.EndNumber & (1 << rd.RepeatNumber)) != 0;
                            if (rd.RepeatNumber > 0 && !validEnding)
                                rd.Skip = true;
                            rd.RepeatAlternative = true;
                        }
                    }
                    else if (component is PtDirection direction)
                    {
                        bool validRepeat = direction.Repeat == 0
                            || (rd.RepeatStart != null && rd.RepeatNumber + 1 == direction.Repeat);
                        bool validDirection = direction.ActiveSymbol == rd.FindActiveSymbol;

                        if (validRepeat && validDirection)
                        {
                            rd.FindActiveSymbol = 0;

                            if (direction.Direction == PtDirection.DirectionFine)
                            {
                                // Marks where to stop playing (usually the end).
                                if (CanUseDirection(direction, useds)) return;
                            }
                            else if (direction.Direction == PtDirection.DirectionDaCapo)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    ApplyRepeats(src, dst, new PtIndex(0, 0, 0), rd, useds);
                                    return;
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegno)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegno, s, p);
                                    if (segno != null)
                                    {
                                        ApplyRepeats(src, dst, segno, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoSegno)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegnoSegno, s, p);
                                    if (segno != null)
                                    {
                                        ApplyRepeats(src, dst, segno, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionToCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var coda = FindUnusedDirection(src, useds, PtDirection.DirectionCoda, -1, -1);
                                    if (coda != null)
                                    {
                                        ApplyRepeats(src, dst, coda, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionToDoubleCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var coda = FindUnusedDirection(src, useds, PtDirection.DirectionDoubleCoda, -1, -1);
                                    if (coda != null)
                                    {
                                        ApplyRepeats(src, dst, coda, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDaCapoAlCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    rd.FindActiveSymbol = PtDirection.ActiveSymbolDc;
                                    ApplyRepeats(src, dst, new PtIndex(0, 0, 0), rd, useds);
                                    return;
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDaCapoAlDoubleCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    rd.FindActiveSymbol = PtDirection.ActiveSymbolDc;
                                    ApplyRepeats(src, dst, new PtIndex(0, 0, 0), rd, useds);
                                    return;
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoAlCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegno, s, p);
                                    if (segno != null)
                                    {
                                        rd.FindActiveSymbol = PtDirection.ActiveSymbolDs;
                                        ApplyRepeats(src, dst, segno, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoAlDoubleCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegno, s, p);
                                    if (segno != null)
                                    {
                                        rd.FindActiveSymbol = PtDirection.ActiveSymbolDs;
                                        ApplyRepeats(src, dst, segno, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoSegnoAlCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegnoSegno, s, p);
                                    if (segno != null)
                                    {
                                        rd.FindActiveSymbol = PtDirection.ActiveSymbolDss;
                                        ApplyRepeats(src, dst, segno, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoSegnoAlDoubleCoda)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegnoSegno, s, p);
                                    if (segno != null)
                                    {
                                        rd.FindActiveSymbol = PtDirection.ActiveSymbolDss;
                                        ApplyRepeats(src, dst, segno, rd, useds);
                                        return;
                                    }
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDaCapoAlFine)
                            {
                                if (CanUseDirection(direction, useds))
                                {
                                    rd.FindActiveSymbol = PtDirection.ActiveSymbolDc;
                                    ApplyRepeats(src, dst, new PtIndex(0, 0, 0), rd, useds);
                                    return;
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoAlFine)
                            {
                                // As in Java: no CanUseDirection check here;
                                // FindUnusedDirection applies it to the segno.
                                var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegno, s, p);
                                if (segno != null)
                                {
                                    rd.FindActiveSymbol = PtDirection.ActiveSymbolDs;
                                    ApplyRepeats(src, dst, segno, rd, useds);
                                    return;
                                }
                            }
                            else if (direction.Direction == PtDirection.DirectionDalSegnoSegnoAlFine)
                            {
                                var segno = FindUnusedDirection(src, useds, PtDirection.DirectionSegnoSegno, s, p);
                                if (segno != null)
                                {
                                    rd.FindActiveSymbol = PtDirection.ActiveSymbolDss;
                                    ApplyRepeats(src, dst, segno, rd, useds);
                                    return;
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>A direction may only be used once (identity comparison, as
    /// in Java where PTDirection does not override equals).</summary>
    private static bool CanUseDirection(PtDirection direction, List<PtDirection> useds)
    {
        foreach (var used in useds)
            if (ReferenceEquals(used, direction)) return false;
        useds.Add(direction);
        return true;
    }

    private static PtIndex? FindUnusedDirection(PtTrack src, List<PtDirection> useds, int value, int sEndIndex, int pEndIndex)
        => FindUnusedDirection(src, useds, value, sEndIndex, pEndIndex, 0);

    private static PtIndex? FindUnusedDirection(PtTrack src, List<PtDirection> useds, int value, int sEndIndex, int pEndIndex, int activeSymbol)
    {
        for (int s = 0; s < (sEndIndex >= 0 ? sEndIndex + 1 : src.Sections.Count); s++)
        {
            var section = src.Sections[s];
            for (int p = 0; p < (s == sEndIndex ? pEndIndex + 1 : section.Positions.Count); p++)
            {
                var position = section.Positions[p];
                for (int c = 0; c < position.Components.Count; c++)
                {
                    if (position.Components[c] is PtDirection direction
                        && direction.Direction == value
                        && (activeSymbol == 0 || direction.ActiveSymbol == activeSymbol))
                    {
                        if (CanUseDirection(direction, useds))
                            return new PtIndex(s, p, 0);
                    }
                }
            }
        }
        return null;
    }

    private sealed class PtIndex
    {
        public int S { get; } // section index
        public int P { get; } // position index
        public int C { get; } // component index

        public PtIndex(int s, int p, int c) { S = s; P = p; C = c; }
    }

    private sealed class SyncData
    {
        public PtIndex? RepeatStart { get; set; } // current repeat-start index
        public bool RepeatInProgress { get; set; }
        public int RepeatNumber { get; set; }
        public bool RepeatAlternative { get; set; } // an alternative ending is running
        public bool Skip { get; set; } // skip following components (wrong ending)
        public int FindActiveSymbol { get; set; } // active symbol to search for (D.C./D.S./D.SS.)
    }
}
