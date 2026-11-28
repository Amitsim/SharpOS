using System;
using System.Collections;
using System.Collections.Generic;

namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }   // records on netstandard2.0

namespace SharpOS.TestKit.Generators
{
    /// <summary>Structural equality so the incremental pipeline caches properly.</summary>
    internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T> where T : IEquatable<T>
    {
        private readonly T[]? _items;
        public EquatableArray(T[] items) { _items = items; }
        public int Length => _items?.Length ?? 0;
        public T this[int i] => _items![i];

        public bool Equals(EquatableArray<T> other)
        {
            if (Length != other.Length) return false;
            for (int i = 0; i < Length; i++) if (!_items![i].Equals(other._items![i])) return false;
            return true;
        }
        public override bool Equals(object? obj) => obj is EquatableArray<T> e && Equals(e);
        public override int GetHashCode() { int h = 17; for (int i = 0; i < Length; i++) h = h * 31 + _items![i].GetHashCode(); return h; }
        public IEnumerator<T> GetEnumerator() { for (int i = 0; i < Length; i++) yield return _items![i]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed record CaseModel(
        string Namespace, string TypeName, bool TypeIsStruct, bool TypeIsStatic, bool TypeIsPartial, bool HasDispose,
        string FilePath, int Position,
        string MethodName, bool MethodIsStatic, string DisplayName, EquatableArray<string> Args,
        string? Skip, uint Flags, uint TimeoutMs, uint MinCpus, uint RequiredClass,
        EquatableArray<string> Traits)
    {
        public string FullType => Namespace.Length == 0 ? TypeName : Namespace + "." + TypeName;
    }
}
