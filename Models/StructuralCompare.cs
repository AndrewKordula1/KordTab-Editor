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

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace KordTab.Models;

/// <summary>
/// Deep structural equality over the song model graph. Used by the undo
/// manager to tell "the action ran but changed nothing" apart from a
/// real edit: a no-op must record no undo step and must leave the redo
/// stack intact. The walk is reflection-based so it covers every public
/// property of every model type (including note effects) without a
/// hand-maintained field list that could silently drift out of date.
/// Back-references (Track.Song, Beat.Measure, Note.Voice, ...) create
/// cycles; a visited reference-pair set keeps the walk finite and treats
/// an already-compared pair as equal.
/// </summary>
public static class StructuralCompare
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();

    public static bool SongsEqual(Song? a, Song? b) => DeepEquals(a, b, new HashSet<RefPair>());

    private static bool DeepEquals(object? a, object? b, HashSet<RefPair> visited)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        var type = a.GetType();
        if (type != b.GetType()) return false;

        if (type.IsPrimitive || type.IsEnum || a is string || a is decimal || a is DateTime || a is TimeSpan)
            return a.Equals(b);

        if (!visited.Add(new RefPair(a, b))) return true; // cycle: already being compared

        if (a is IEnumerable ea && b is IEnumerable eb)
        {
            var la = new List<object?>();
            foreach (var item in ea) la.Add(item);
            var lb = new List<object?>();
            foreach (var item in eb) lb.Add(item);
            if (la.Count != lb.Count) return false;
            for (int i = 0; i < la.Count; i++)
                if (!DeepEquals(la[i], lb[i], visited)) return false;
            return true;
        }

        foreach (var prop in ComparableProperties(type))
        {
            object? va, vb;
            try { va = prop.GetValue(a); vb = prop.GetValue(b); }
            catch { return false; } // a getter that throws: treat as changed (safe direction)
            if (!DeepEquals(va, vb, visited)) return false;
        }
        return true;
    }

    private static PropertyInfo[] ComparableProperties(Type type)
        => PropertyCache.GetOrAdd(type, static t =>
        {
            var props = new List<PropertyInfo>();
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                if (typeof(Delegate).IsAssignableFrom(p.PropertyType)) continue;
                props.Add(p);
            }
            return props.ToArray();
        });

    private readonly struct RefPair : IEquatable<RefPair>
    {
        private readonly object _a;
        private readonly object _b;
        public RefPair(object a, object b) { _a = a; _b = b; }
        public bool Equals(RefPair other) => ReferenceEquals(_a, other._a) && ReferenceEquals(_b, other._b);
        public override bool Equals(object? obj) => obj is RefPair other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(_a), RuntimeHelpers.GetHashCode(_b));
    }
}
