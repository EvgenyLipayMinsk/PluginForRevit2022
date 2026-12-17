using System;
using System.Collections.Generic;

namespace PluginForRevit2022.Core.Clashes
{
    internal sealed class SpatialGrid<T>
    {
        internal const double DefaultCellSize = 2000 / 304.8;
        private const int MaxCells = 2048;
        private readonly double _cellSize;
        private readonly Dictionary<T, (Entry Bounds, Entry Indexed)> _entries = new Dictionary<T, (Entry, Entry)>();
        private readonly Dictionary<(long, long), HashSet<T>> _cells = new Dictionary<(long, long), HashSet<T>>();
        private readonly HashSet<T> _large = new HashSet<T>();

        public SpatialGrid(double cellSize = DefaultCellSize)
        {
            if (cellSize <= 0 || double.IsNaN(cellSize) || double.IsInfinity(cellSize))
                throw new ArgumentOutOfRangeException(nameof(cellSize));
            _cellSize = cellSize;
        }

        public void Add(T item, double minX, double minY, double maxX, double maxY) =>
            Add(item, minX, minY, maxX, maxY, minX, minY, maxX, maxY);

        internal void Add(T item, double minX, double minY, double maxX, double maxY,
            double indexMinX, double indexMinY, double indexMaxX, double indexMaxY)
        {
            Remove(item);
            var bounds = new Entry(minX, minY, maxX, maxY);
            var indexed = new Entry(indexMinX, indexMinY, indexMaxX, indexMaxY);
            _entries.Add(item, (bounds, indexed));
            var cells = Cells(indexed);
            if (cells == null)
            {
                _large.Add(item);
                return;
            }

            foreach (var key in cells)
            {
                if (!_cells.TryGetValue(key, out var set))
                    _cells[key] = set = new HashSet<T>();
                set.Add(item);
            }
        }

        public void Remove(T item)
        {
            if (!_entries.TryGetValue(item, out var entry)) return;
            _entries.Remove(item);
            if (_large.Remove(item)) return;
            foreach (var key in Cells(entry.Indexed))
            {
                var set = _cells[key];
                set.Remove(item);
                if (set.Count == 0) _cells.Remove(key);
            }
        }

        public IEnumerable<T> Search(double minX, double minY, double maxX, double maxY)
        {
            var query = new Entry(minX, minY, maxX, maxY);
            var cells = Cells(query);
            if (cells == null)
            {
                foreach (var pair in _entries)
                    if (pair.Value.Bounds.Overlaps(query)) yield return pair.Key;
                yield break;
            }

            var seen = new HashSet<T>();
            foreach (var key in cells)
            {
                if (!_cells.TryGetValue(key, out var set)) continue;
                foreach (T item in set)
                    if (seen.Add(item) && _entries[item].Bounds.Overlaps(query)) yield return item;
            }
            foreach (T item in _large)
                if (_entries[item].Bounds.Overlaps(query)) yield return item;
        }

        private long Cell(double coordinate) => (long)Math.Floor(coordinate / _cellSize);

        private IEnumerable<(long, long)> Cells(Entry box)
        {
            long left = Cell(box.MinX), right = Cell(box.MaxX), bottom = Cell(box.MinY), top = Cell(box.MaxY);
            long width = right - left + 1, height = top - bottom + 1;
            return width > MaxCells || height > MaxCells || width * height > MaxCells
                ? null : Enumerate(left, right, bottom, top);
        }

        private static IEnumerable<(long, long)> Enumerate(long left, long right, long bottom, long top)
        {
            for (long x = left; x <= right; x++)
                for (long y = bottom; y <= top; y++)
                    yield return (x, y);
        }

        private readonly struct Entry
        {
            public readonly double MinX, MinY, MaxX, MaxY;

            public Entry(double minX, double minY, double maxX, double maxY)
            {
                MinX = minX;
                MinY = minY;
                MaxX = maxX;
                MaxY = maxY;
            }

            public bool Overlaps(Entry other) =>
                MinX <= other.MaxX && other.MinX <= MaxX && MinY <= other.MaxY && other.MinY <= MaxY;
        }
    }
}
