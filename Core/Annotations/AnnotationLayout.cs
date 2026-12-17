using System;
using System.Collections.Generic;
using System.Linq;

namespace PluginForRevit2022.Core.Annotations
{
    /// <summary>Причины блокировки места аннотации (ключи отчётов blockedBy / primaryBlocker).</summary>
    internal static class ObstacleKind
    {
        public const string DimensionLabel = "dimension_label";
        public const string DimensionLine = "dimension_line";
        public const string Tag = "tag";
        public const string Text = "text";
        public const string Equipment = "equipment";
        /// <summary>Труба на виде: текст (голова марки, подпись, примечание) на неё не ложится, выноска может её пересекать.</summary>
        public const string Pipe = "pipe";
        public const string LeaderCross = "leader_cross";
    }

    /// <summary>Итог проверки кандидата: Reason == null — место свободно; Score — мера наложения для выбора минимума.</summary>
    internal struct Verdict
    {
        public string Reason;
        public double Score;
        public bool IsFree => Reason == null;
    }

    internal sealed class Choice<T>
    {
        public T Chosen;
        public bool Found;
        /// <summary>Свободного места нет, выбран кандидат с минимальным наложением.</summary>
        public bool Overlap;
        public Dictionary<string, int> Blocked = new Dictionary<string, int>();
        /// <summary>Основная причина блокировки (у кого заблокировано больше всего кандидатов), "none" если кандидатов нет.</summary>
        public string Primary = "none";
    }

    internal struct SideCandidate
    {
        public double Distance;
        /// <summary>+1 или -1: сторона от оси объекта.</summary>
        public int Side;
        /// <summary>Сдвиг вдоль объекта вместе с точкой привязки выноски.</summary>
        public double Shift;
    }

    /// <summary>
    /// Общий механизм разводки аннотаций: порядок кандидатов и выбор. Работает в координатах вида (футы), без Revit API.
    /// Клиенты: размещение новой марки, размещение нового размера, перемещение существующей аннотации.
    /// </summary>
    internal static class AnnotationLayout
    {
        /// <summary>Есть ли среди точек цепочки обе границы сегмента (две разные точки в пределах допуска).</summary>
        public static bool ContainsSegment(IEnumerable<double> points, double from, double to, double tolerance)
        {
            var list = points.ToList();
            int first = list.FindIndex(p => Math.Abs(p - from) <= tolerance);
            return first >= 0 && list.Where((p, i) => i != first).Any(p => Math.Abs(p - to) <= tolerance &&
                Math.Abs(p - list[first]) > 1e-9);
        }

        /// <summary>
        /// Части цепочки после удаления сегментов: removed[i] — сегмент между точками i и i+1.
        /// Возвращает диапазоны точек (включительно), соединённых оставшимися сегментами.
        /// </summary>
        public static List<(int From, int To)> KeptRanges(IReadOnlyList<bool> removed)
        {
            var result = new List<(int, int)>();
            for (int i = 0; i < removed.Count; i++)
            {
                if (removed[i]) continue;
                int from = i;
                while (i + 1 < removed.Count && !removed[i + 1]) i++;
                result.Add((from, i + 1));
            }
            return result;
        }

        /// <summary>
        /// Расстояния от объекта (футы модели) по листу в мм: preferred, и шаг 4 мм до max, не ближе min.
        /// Порядок: по возрастанию |d - preferred|, при равенстве ближние первыми.
        /// </summary>
        public static List<double> Distances(double minPaperMm, double preferredPaperMm, double maxPaperMm, double scale)
        {
            var values = new List<double> { preferredPaperMm };
            for (double d = 4; d <= maxPaperMm + 1e-9; d += 4) values.Add(d);
            values.Add(minPaperMm);
            return values.Where(d => d >= minPaperMm - 1e-9 && d <= Math.Max(maxPaperMm, preferredPaperMm) + 1e-9 && d > 0)
                .Select(d => Math.Round(d, 3, MidpointRounding.AwayFromZero)).Distinct()
                .OrderBy(d => Math.Abs(d - preferredPaperMm)).ThenBy(d => d)
                .Select(d => d / 304.8 * scale).ToList();
        }

        /// <summary>Сдвиги вдоль объекта: 0, шаг половины ширины марки и доли длины 1/4, 3/8; ближние первыми.</summary>
        public static List<double> AlongShifts(double limit, double width)
        {
            var values = new List<double> { 0 };
            double step = width / 2;
            for (int i = 1; i <= 12 && i * step <= limit; i++) { values.Add(i * step); values.Add(-i * step); }
            foreach (double fraction in new[] { 0.25, 0.375 })
            {
                double shift = fraction * 2 * limit;
                if (shift <= limit) { values.Add(shift); values.Add(-shift); }
            }
            var result = new List<double>();
            foreach (double value in values.OrderBy(Math.Abs).ThenBy(value => value < 0 ? 1 : 0))
                if (!result.Any(existing => Math.Abs(existing - value) < 1e-6)) result.Add(value);
            return result;
        }

        /// <summary>Равномерные сдвиги 0, +1, -1, +2, -2, ... count шагов (для размеров).</summary>
        public static List<double> UniformShifts(double step, int count)
        {
            var result = new List<double> { 0 };
            for (int i = 1; i <= count; i++) { result.Add(i * step); result.Add(-i * step); }
            return result;
        }

        /// <summary>
        /// Кандидаты «сторона × расстояние × сдвиг». shiftOuter = true (марки): для каждого сдвига все расстояния по сторонам (+, -);
        /// false (размеры): для каждого расстояния и стороны все сдвиги.
        /// </summary>
        public static IEnumerable<SideCandidate> Sides(IEnumerable<double> distances, IEnumerable<double> shifts, bool shiftOuter)
        {
            var distanceList = distances.ToList();
            var shiftList = shifts.ToList();
            if (shiftOuter)
            {
                foreach (double shift in shiftList)
                    foreach (double distance in distanceList)
                        for (int side = 1; side >= -1; side -= 2)
                            yield return new SideCandidate { Distance = distance, Side = side, Shift = shift };
            }
            else
            {
                foreach (double distance in distanceList)
                    for (int side = 1; side >= -1; side -= 2)
                        foreach (double shift in shiftList)
                            yield return new SideCandidate { Distance = distance, Side = side, Shift = shift };
            }
        }

        /// <summary>Кандидаты для точечного объекта (стояк): на каждом расстоянии 8 направлений через 45°.</summary>
        public static IEnumerable<(double Dx, double Dy)> Around(IEnumerable<double> distances)
        {
            foreach (double distance in distances)
                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4;
                    yield return (Math.Cos(angle) * distance, Math.Sin(angle) * distance);
                }
        }

        /// <summary>
        /// Выбор: первый свободный кандидат; иначе (allowOverlap) кандидат с минимальным наложением и Overlap = true.
        /// В любом случае возвращается разбивка причин блокировки.
        /// </summary>
        public static Choice<T> Choose<T>(IEnumerable<T> candidates, Func<T, Verdict> evaluate, bool allowOverlap)
        {
            var choice = new Choice<T>();
            T best = default(T);
            bool hasBest = false;
            double bestScore = double.MaxValue;
            foreach (T candidate in candidates)
            {
                Verdict verdict = evaluate(candidate);
                if (verdict.IsFree) { choice.Chosen = candidate; choice.Found = true; return Finish(choice); }
                choice.Blocked[verdict.Reason] = choice.Blocked.TryGetValue(verdict.Reason, out int count) ? count + 1 : 1;
                if (verdict.Score < bestScore) { bestScore = verdict.Score; best = candidate; hasBest = true; }
            }
            if (allowOverlap && hasBest) { choice.Chosen = best; choice.Found = true; choice.Overlap = true; }
            return Finish(choice);
        }

        /// <summary>Проверяет только конфликтующих участников, начиная с наименее дорогого сдвига.</summary>
        public static Choice<T> ChooseMove<T>(IEnumerable<T> candidates, Func<T, bool> isConflicted,
            Func<T, int> cost, Func<T, bool> isPlaced, Func<T, double> shift, double maxShift, Func<T, Verdict> evaluate)
        {
            var ordered = candidates.Where(candidate => isConflicted(candidate) && shift(candidate) <= maxShift + 1e-9)
                .OrderBy(cost).ThenByDescending(isPlaced).ThenBy(shift);
            return Choose(ordered, evaluate, allowOverlap: false);
        }

        private static Choice<T> Finish<T>(Choice<T> choice)
        {
            if (choice.Blocked.Count != 0) choice.Primary = choice.Blocked.OrderByDescending(item => item.Value).First().Key;
            return choice;
        }
    }
}
