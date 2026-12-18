using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Web.Script.Serialization;
using OfficeOpenXml;
using ARBM.CableJournalExporter.Models;

class ReflectionSmoke
{
    static Assembly plugin;
    static string folder;
    static void Check(bool ok, string text) { if (!ok) throw new Exception(text); }
    static object Args(Dictionary<string, object> values) => Activator.CreateInstance(plugin.GetType("PluginForRevit2022.Mcp.McpArgs"), new object[] { values });
    static object Call(string type, string method, params object[] args)
    {
        try { return plugin.GetType("PluginForRevit2022.Core." + type).GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    static Dictionary<string, object> Manage(Dictionary<string, object> values) => (Dictionary<string, object>)Call("ClashReportFileOperations", "Manage", null, "Test", Args(values));
    // Чистая геометрия общего модуля разводки аннотаций (Core/Annotations), без Revit.
    static Type Layout(string name) => plugin.GetType("PluginForRevit2022.Core.Annotations." + name);
    static object Make(string type, params object[] fieldValues)
    {
        object value = Activator.CreateInstance(Layout(type));
        for (int i = 0; i + 1 < fieldValues.Length; i += 2) Layout(type).GetField((string)fieldValues[i]).SetValue(value, fieldValues[i + 1]);
        return value;
    }
    static object Box(double l, double r, double b, double t) => Make("ViewBox", "Left", l, "Right", r, "Bottom", b, "Top", t);
    static object Invoke(object target, string method, params object[] args) => target.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Invoke(target, args);
    static object Static(string type, string method, params object[] args)
    {
        try { return Layout(type).GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, args); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }
    static object Strip(double ax, double ay, double bx, double by) => Static("OrientedBox", "Strip", ax, ay, bx, by, 0.1);
    static bool Conflicts(object a, object b) => (bool)Invoke(a, "ConflictsWith", b);
    static void CheckAnnotationProfiles()
    {
        Type profileType = Layout("AnnotationProfile");
        object Profile(string name, string prefix, string comment)
        {
            object p = Activator.CreateInstance(profileType);
            profileType.GetProperty("Name").SetValue(p, name);
            profileType.GetProperty("SystemPrefixes").SetValue(p, new[] { prefix });
            profileType.GetProperty("Comments").SetValue(p, new[] { comment });
            return p;
        }

        Array profiles = Array.CreateInstance(profileType, 2);
        profiles.SetValue(Profile("ПТ", "В21", "АПТ"), 0);
        profiles.SetValue(Profile("ВПВ", "В2", "ВПВ"), 1);
        object Resolve(string chosen, string abbreviation, string comment, Dictionary<string, string> systemMap = null) =>
            Static("AnnotationProfiles", "ResolveSignals", chosen, abbreviation, comment, null, null, systemMap, profiles);
        object Property(object result, string name) => result.GetType().GetProperty(name).GetValue(result);
        string NameOf(object result) => (string)Property(Property(result, "Profile"), "Name");

        Check(NameOf(Resolve(null, " В21-1 ", null)) == "ПТ", "Longest annotation system prefix lost to V2");
        Check((string)Property(Resolve(null, "В21", "система ВПВ"), "Reason") == "conflicting_system",
            "Contradictory annotation system signs accepted");
        Check(NameOf(Resolve("ВПВ", "В21", "АПТ")) == "ВПВ", "Explicit annotation profile did not override detection");
        Check(NameOf(Resolve(null, "В21", "АПТ", new Dictionary<string, string> { ["В21"] = "ВПВ" })) == "ВПВ",
            "Explicit system map did not resolve conflict");
        Check((string)Property(Resolve(null, "X99", null), "Reason") == "unknown_system", "Unknown annotation system accepted");
        var presetOnly = Static("AnnotationProfiles", "ResolveSignals", null, "В21", null, null, null, null,
            Array.CreateInstance(profileType, 0));
        Check((string)Property(presetOnly, "Reason") == "profile_not_configured" && Property(presetOnly, "Profile") == null,
            "Uninstalled annotation preset was used for placement");
        Console.WriteLine("PASS: annotation profile longest prefix, overrides, conflicts, and inactive presets");
    }

    static void CheckAnnotationLayout()
    {
        object a = Box(0, 2, 0, 2), b = Box(1, 3, 1, 3), c = Box(2, 4, 0, 2);
        Check((bool)Invoke(a, "Overlaps", b) && !(bool)Invoke(a, "Overlaps", c), "ViewBox overlap: touching edges must not collide.");
        Check(Math.Abs((double)Invoke(a, "OverlapArea", b) - 1) < 1e-9, "ViewBox overlap area.");
        // Полосы: параллельные конфликтуют, под углом и разведённые — нет; линия против текста не конфликт.
        object horizontal = Strip(0, 0, 10, 0);
        Check(Conflicts(horizontal, Strip(0, 0.1, 10, 0.1)), "Parallel overlapping strips must conflict.");
        Check(!Conflicts(horizontal, Strip(5, -5, 5, 5)), "Crossing strips must not conflict.");
        Check(Conflicts(horizontal, Strip(0, 0, 10, 0.5)), "Strip within 5 degrees is parallel.");
        Check(!Conflicts(horizontal, Strip(0, 0, 10, 3)), "Strip beyond 5 degrees is not parallel.");
        Check(!Conflicts(horizontal, Strip(0, 1, 10, 1)), "Separated strips must not conflict.");
        object label = Static("OrientedBox", "Label", 5.0, 0.0, 1.0, 0.0, 2.0, 0.5);
        Check(!Conflicts(horizontal, label), "Strip against text is not a conflict.");
        Check(Conflicts(label, Static("OrientedBox", "Label", 5.5, 0.1, 1.0, 0.0, 2.0, 0.5)), "Overlapping labels must conflict.");
        // Выноска пересекает подпись.
        object[] ends = { Tuple.Create(5.0, 0.0) };
        var boxes = new System.Collections.Generic.List<object> { Box(2, 3, -1, 1) };
        var tupleType = typeof(ValueTuple<double, double>);
        var endList = Array.CreateInstance(tupleType, 1);
        endList.SetValue(new ValueTuple<double, double>(5, 0), 0);
        var listType = typeof(System.Collections.Generic.List<>).MakeGenericType(Layout("ViewBox"));
        var typed = Activator.CreateInstance(listType);
        listType.GetMethod("Add").Invoke(typed, new[] { Box(2, 3, -1, 1) });
        Check((bool)Static("AnnotationGeometry", "LeaderCrosses", 0.0, 0.0, endList, typed), "Leader must cross the box.");
        Check(!(bool)Static("AnnotationGeometry", "LeaderCrosses", 0.0, 3.0, endList, typed), "Leader above the box must not cross it.");
        // Порядок кандидатов.
        var distances = (System.Collections.Generic.List<double>)Static("AnnotationLayout", "Distances", 5.0, 12.0, 40.0, 1.0);
        Check(Math.Abs(distances[0] - 12 / 304.8) < 1e-12 && Math.Abs(distances[1] - 8 / 304.8) < 1e-12 && Math.Abs(distances[2] - 16 / 304.8) < 1e-12,
            "Distances must start at the preferred value, then by closeness.");
        Check(distances.All(d => d >= 5 / 304.8 - 1e-12 && d <= 40 / 304.8 + 1e-12), "Distances out of range.");
        var sideType = Layout("SideCandidate");
        string Order(bool shiftOuter)
        {
            var items = ((System.Collections.IEnumerable)Static("AnnotationLayout", "Sides", new[] { 1.0, 2.0 }, new[] { 0.0, 5.0 }, shiftOuter)).Cast<object>();
            return string.Join(" ", items.Select(i => string.Format("{0}{1}@{2}",
                sideType.GetField("Distance").GetValue(i), (int)sideType.GetField("Side").GetValue(i) > 0 ? "+" : "-", sideType.GetField("Shift").GetValue(i))));
        }
        Check(Order(true) == "1+@0 1-@0 2+@0 2-@0 1+@5 1-@5 2+@5 2-@5", "Mark candidate order (shift outer): " + Order(true));
        Check(Order(false) == "1+@0 1+@5 1-@0 1-@5 2+@0 2+@5 2-@0 2-@5", "Dimension candidate order (side outer): " + Order(false));
        var around = ((System.Collections.IEnumerable)Static("AnnotationLayout", "Around", new[] { 1.0 })).Cast<object>().ToList();
        Check(around.Count == 8, "Eight directions around a point object.");
        // Проверка места: оборудование и подписи блокируют, линия под углом — нет.
        object obstacles = Activator.CreateInstance(Layout("AnnotationObstacles"));
        var equipment = (System.Collections.IList)Layout("AnnotationObstacles").GetField("Equipment").GetValue(obstacles);
        equipment.Add(Box(0, 2, 0, 2));
        object verdict = Invoke(obstacles, "Evaluate", Box(1, 3, 1, 3), 1.0, 1.0, null, 1.0, 0.0, null);
        Check((string)Layout("Verdict").GetField("Reason").GetValue(verdict) == "equipment", "Equipment must block the head.");
        verdict = Invoke(obstacles, "Evaluate", Box(5, 6, 5, 6), 5.0, 5.0, null, 1.0, 0.0, null);
        Check(Layout("Verdict").GetField("Reason").GetValue(verdict) == null, "Free place must have no blocker.");
        Console.WriteLine("PASS: annotation layout geometry, parallel strips, leader crossing and candidate order");
        // Повтор сегментов поперечной цепочки: пример из модели (оси веток и точки цепочки питающей трубы, мм).
        double[] branches = { 165160, 166405, 167585, 168782, 169720, 171685 };
        double[] feeder = { 176880, 176560, 175985, 174700, 172985, 171685, 169985, 169720, 169198 };
        var repeated = Enumerable.Range(1, branches.Length - 1)
            .Select(i => (bool)Static("AnnotationLayout", "ContainsSegment", feeder, branches[i - 1], branches[i], 5.0)).ToArray();
        Check(repeated.SequenceEqual(new[] { false, false, false, false, true }), "Only the segment measured along the feeder is repeated.");
        Check(!(bool)Static("AnnotationLayout", "ContainsSegment", new[] { 10.0 }, 8.0, 12.0, 5.0), "One point is not a segment.");
        string Ranges(params bool[] removed) => string.Join(" ", ((System.Collections.Generic.List<ValueTuple<int, int>>)
            Static("AnnotationLayout", "KeptRanges", removed)).Select(r => r.Item1 + "-" + r.Item2));
        Check(Ranges(repeated) == "0-4", "Tail segment must be cut: " + Ranges(repeated));
        Check(Ranges(false, true, true, false, false) == "0-1 3-5", "Middle segments split the chain.");
        Check(Ranges(true, true) == "", "Fully repeated chain must disappear.");
        Console.WriteLine("PASS: repeated transverse segments are cut and the rest of the chain is kept");
    }
    static void CheckAnnotationArrangeChoice()
    {
        var method = Layout("AnnotationLayout").GetMethod("ChooseMove",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(typeof(int));
        var verdictType = Layout("Verdict");
        var candidate = Expression.Parameter(typeof(int), "candidate");
        var free = Expression.Constant(Make("Verdict"), verdictType);
        var blocked = Expression.Constant(Make("Verdict", "Reason", "equipment", "Score", 1.0), verdictType);
        const int pinnedCandidate = 6;
        var evaluate = Expression.Lambda(
            Expression.Condition(Expression.Equal(candidate, Expression.Constant(pinnedCandidate)), blocked, free),
            candidate).Compile();
        // Набор перемешан, чтобы порядок входа не мог подменить проверку приоритета.
        var moves = new[]
        {
            (Conflicted: true, Cost: 2, Placed: true, Shift: 1.0),
            (Conflicted: true, Cost: 1, Placed: false, Shift: 1.0),
            (Conflicted: true, Cost: 1, Placed: true, Shift: 3.0),
            (Conflicted: true, Cost: 1, Placed: true, Shift: 2.0),
            (Conflicted: false, Cost: 0, Placed: true, Shift: 1.0),
            (Conflicted: true, Cost: 0, Placed: true, Shift: 4.0),
            (Conflicted: true, Cost: 0, Placed: true, Shift: 1.0),
        };
        object Choose(int[] ids, double maxShift) => method.Invoke(null, new object[]
        {
            ids, new Func<int, bool>(i => moves[i].Conflicted), new Func<int, int>(i => moves[i].Cost),
            new Func<int, bool>(i => moves[i].Placed), new Func<int, double>(i => moves[i].Shift), maxShift, evaluate,
        });
        bool Found(object result) => (bool)result.GetType().GetField("Found").GetValue(result);
        int Chosen(object result) => (int)result.GetType().GetField("Chosen").GetValue(result);
        var chosen = Choose(new[] { 0, 1, 2, 3, 4, 5, 6 }, 3.0);
        Check(Found(chosen) && Chosen(chosen) == 3, "Arrangement must prefer lower move cost, then a plug-in annotation, then shorter shift, skipping conflicts.");
        Check(!Found(Choose(new[] { 4 }, 3.0)), "Arrangement must not move objects on a conflict-free view.");
        Check(!Found(Choose(new[] { 5 }, 3.0)), "Arrangement must reject a free move beyond maxShift.");
        var onBoundary = Choose(new[] { 2 }, 3.0);
        Check(Found(onBoundary) && Chosen(onBoundary) == 2, "Arrangement must accept a valid move at maxShift.");
        Console.WriteLine("PASS: annotation arrangement priority, idempotent clean view and max shift");
    }
    // Система труб по значению параметра и разбор настроек панели «Трубопроводы» (без Revit).
    static void CheckPipeSystemRules()
    {
        bool? Same(string a, string b) => (bool?)Call("Piping.PipeConnectionMath", "SameByValue", a, b);
        Check(Same("В21.1-5", "в21.1-5") == true, "Equal values differing only in case must be one system.");
        Check(Same("B21.1-5", "В21.1-5") == true, "Latin look-alike letters must equal Cyrillic ones.");
        Check(Same(" АПТ ", "апт") == true, "Surrounding spaces must not matter.");
        Check(Same("В21.1-5", "В21.2-2") == false, "Different non-empty values must be different systems.");
        Check(Same("", "В21.1-5") == null && Same(null, "В21.1-5") == null && Same("В21.1-5", "  ") == null && Same(null, null) == null,
            "An empty value on either side must leave the decision to the system type.");

        Type store = plugin.GetType("PluginForRevit2022.Core.Piping.PipeConnectionSettingsStore");
        Type settingsType = plugin.GetType("PluginForRevit2022.Core.Piping.PipeConnectionSettings");
        object Parse(string json) => store.GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Invoke(null, new object[] { json });
        object Get(object target, string name) => target.GetType().GetProperty(name).GetValue(target);
        // Старый JSON: ключи Systems и TapType удалены из модели, Worksets ещё нет.
        object old = Parse("{\"PipeType\":\"Тип\",\"TapType\":\"Врезка\",\"Systems\":\"В21, В2\",\"MatchParameter\":\"Комментарии\",\"SearchMm\":1200}");
        Check((string)Get(old, "PipeType") == "Тип" && (double)Get(old, "SearchMm") == 1200, "Old settings must keep known fields.");
        var worksets = (List<string>)Get(old, "Worksets");
        Check(worksets != null && worksets.Count == 0, "A missing Worksets key must become an empty list.");
        Check(settingsType.GetProperty("TapType") == null && settingsType.GetProperty("Systems") == null, "TapType and Systems must be removed from the settings.");
        object nulls = Parse("{\"Worksets\":null,\"MatchParameter\":null,\"CommentRules\":null}");
        Check(((List<string>)Get(nulls, "Worksets")).Count == 0 && (string)Get(nulls, "MatchParameter") == "" && Get(nulls, "CommentRules") != null,
            "Null lists must become empty and a null MatchParameter must mean not comparing.");
        object created = Activator.CreateInstance(settingsType);
        Check((string)Get(created, "MatchParameter") == "Комментарии", "A new settings object must compare Комментарии by default.");
        object saved = Parse("{\"Worksets\":[\" КР \",\"кр\",\"ОВ\",\"\"]}");
        var cleaned = (List<string>)settingsType.GetMethod("WorksetList").Invoke(saved, null);
        Check(cleaned.Count == 2 && cleaned[0] == "КР" && cleaned[1] == "ОВ", "WorksetList must trim and drop blanks and case-insensitive duplicates.");
        Console.WriteLine("PASS: pipe system by parameter value rules and pipe settings parsing");
    }

    static void CheckPipeConnectionMath()
    {
        double Distance(params double[] points) => (double)Call("Piping.PipeConnectionMath", "SegmentDistanceSquared",
            points.Select(x => (object)x).ToArray());
        Check(Distance(-1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1, 0) < 1e-10, "Crossing segment axes must have zero distance.");
        Check(Math.Abs(Distance(-1, 0, 0, 1, 0, 0, 0, -1, 2, 0, 1, 2) - 4) < 1e-10,
            "The nearest points of skew segments lie inside both segments.");
        Check(Math.Abs(Distance(0, 0, 0, 2, 0, 0, 1, 3, 0, 4, 3, 0) - 9) < 1e-10, "Parallel segments.");
        Check(Math.Abs(Distance(0, 0, 0, 0, 0, 0, 1, 1, 0, 1, 2, 0) - 2) < 1e-10, "Degenerate point segment.");
        Check(Math.Abs(Distance(0, 0, 0, 1, 0, 0, 3, 4, 0, 4, 4, 0) - 20) < 1e-10,
            "Axis intersections beyond an endpoint must not affect the segment distance.");

        bool Blocked(double anchor, double tested, double next) =>
            (bool)Call("Piping.PipeConnectionMath", "BlocksFarther", anchor, tested, next);
        Check(Blocked(0, 50, 100) && Blocked(0, -50, -100), "A colliding vertical leg stays blocked when extended.");
        Check(!Blocked(0, 50, -100) && !Blocked(0, 50, 25) && !Blocked(0, 0, 100),
            "Do not prune the opposite direction, a shorter leg or a leg of zero length.");

        var preferred = new object[] { "main", new[] { "sprinkler", " " }, false };
        Check((string)Call("Piping.PipeConnectionMath", "ChooseComments", preferred) == "main" && (bool)preferred[2],
            "A pipe comment wins and a conflicting sprinkler comment is reported.");
        var fallback = new object[] { " ", new[] { "", " first ", " first " }, false };
        Check((string)Call("Piping.PipeConnectionMath", "ChooseComments", fallback) == " first " && !(bool)fallback[2],
            "The first nonblank fallback wins and retains its exact text.");
        var empty = new object[] { null, new[] { "", " " }, false };
        Check(Call("Piping.PipeConnectionMath", "ChooseComments", empty) == null && !(bool)empty[2],
            "Blank comments must not be written.");

        object table = Call("Piping.BranchSizing", "Template");
        double Dn(int count, double length)
        {
            object row = Invoke(table, "Find", count, length);
            return (double)row.GetType().GetProperty("DnMm").GetValue(row);
        }
        Check(Dn(1, 999) == 20 && Dn(1, 1000) == 25 && Dn(3, 4000) == 32 && Dn(4, 4000) == 40,
            "Project sizing table: length boundary and increased head count.");
        Console.WriteLine("PASS: pipe segment distance, elevation pruning, comment choice and sizing thresholds");
    }

    static void CheckClashSpatialGrid()
    {
        Type gridType = plugin.GetType("PluginForRevit2022.Core.Clashes.SpatialGrid`1").MakeGenericType(typeof(int));
        object grid = Activator.CreateInstance(gridType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { 10.0 }, null);
        var add = gridType.GetMethod("Add", new[] { typeof(int), typeof(double), typeof(double), typeof(double), typeof(double) });
        void Add(int id, double x1, double y1, double x2, double y2) => add.Invoke(grid, new object[] { id, x1, y1, x2, y2 });
        Add(1, -800.0, -1.0, 700.0, 1.0);
        Add(2, -11.0, -11.0, -10.0, -10.0);
        Add(3, 30.0, 30.0, 40.0, 40.0);
        Add(4, -50000.0, 10.0, 50000.0, 15.0);
        int[] Search(double x1, double y1, double x2, double y2) =>
            ((IEnumerable<int>)Invoke(grid, "Search", x1, y1, x2, y2)).ToArray();
        Check(Search(-350, 0, 350, 0).Count(x => x == 1) == 1, "A long obstacle is found in the middle and returned once.");
        Check(Search(-10, -10, -10, -10).Contains(2), "Negative coordinates and exact cell boundary must retain the obstacle.");
        Check(!Search(-50, -50, -49, -49).Contains(3), "Unrelated cells must be excluded.");
        Check(Search(0, 12, 1, 13).Contains(4), "Large obstacles outside the cell quota must remain searchable.");
        Invoke(grid, "Remove", 1);
        Check(!Search(-350, 0, 350, 0).Contains(1), "Removed obstacles must disappear from every bucket.");
        Console.WriteLine("PASS: clash grid long obstacle, negative cells, boundary and removal");
    }

    static Func<long, T> BranchFixtureReader<T>(Dictionary<long, object> graph) =>
        id => graph.TryGetValue(id, out object node) ? (T)node : default(T);

    static void CheckResizeConnectors()
    {
        var method = plugin.GetType("PluginForRevit2022.Core.Piping.PipeBranchResize")
            .GetMethod("ShouldResizeConnector", BindingFlags.Static | BindingFlags.NonPublic);
        var parameters = method.GetParameters();
        bool Resize(string connector, string shape, bool grows) => (bool)method.Invoke(null, new object[] {
            Enum.Parse(parameters[0].ParameterType, connector), Enum.Parse(parameters[1].ParameterType, shape), grows });
        Check(Resize("End", "Round", true), "Round end connection must grow");
        Check(!Resize("Curve", "Round", true), "Drop takeoff on the branch must retain its diameter");
        Check(!Resize("End", "Round", false), "Unchanged pipe must retain its fitting size");
        Check(!Resize("End", "Rectangular", true), "Non-round fitting cannot be resized by radius");
        Console.WriteLine("PASS: fitting resize only at round connections to growing pipe ends");
    }

    static void CheckBranchTopology()
    {
        Type nodeType = plugin.GetType("PluginForRevit2022.Core.Piping.BranchNode");
        Type kindType = plugin.GetType("PluginForRevit2022.Core.Piping.BranchNodeKind");
        var graph = new Dictionary<long, object>();
        void Node(long id, string kind, bool horizontal, double length, bool junction, params long[] neighbors) =>
            graph.Add(id, Activator.CreateInstance(nodeType, id, Enum.Parse(kindType, kind), horizontal, length, junction, neighbors));
        void Pipe(long id, bool horizontal, double length, bool junction, params long[] neighbors) =>
            Node(id, "Pipe", horizontal, length, junction, neighbors);
        void Fitting(long id, bool junction, params long[] neighbors) => Node(id, "Fitting", false, 0, junction, neighbors);
        void Main(long id) => Node(id, "Main", false, 0, false);
        void Head(long id, long neighbor) => Node(id, "Sprinkler", false, 0, false, neighbor);
        void Cap(long id, long neighbor) => Node(id, "Cap", false, 0, false, neighbor);
        object Walk(long start, Func<bool> stop = null, HashSet<long> heads = null)
        {
            MethodInfo reader = typeof(ReflectionSmoke).GetMethod(nameof(BranchFixtureReader), BindingFlags.Static | BindingFlags.NonPublic);
            var read = reader.MakeGenericMethod(nodeType).Invoke(null, new object[] { graph });
            return Call("Piping.BranchTopology", "Walk", start, read, stop, false, heads);
        }
        object Property(object result, string name) => result.GetType().GetProperty(name).GetValue(result);
        HashSet<long> Ids(object result, string name) => (HashSet<long>)Property(result, name);
        string Failure(object result) => (string)Property(result, "FailureReason");
        void Defined(object result, double length, long[] pipes, long[] sprinklers)
        {
            Check(Failure(result) == null, "Expected a branch, received " + Failure(result));
            Check(Ids(result, "PipeIds").SetEquals(pipes), "Unexpected pipes in the branch.");
            Check(Ids(result, "SprinklerIds").SetEquals(sprinklers), "Unexpected sprinklers in the branch.");
            Check(Math.Abs((double)Property(result, "LengthMm") - length) < 1e-8, "Unexpected branch length.");
        }

        // Одна врезка в магистраль, три врезки по длине ветки, горизонтальная и вертикальная заглушки.
        Main(1); Fitting(2, true, 1, 3); Pipe(3, true, 2000, true, 2, 4, 5, 6, 7, 17); Cap(4, 3);
        Fitting(5, true, 3, 8); Fitting(6, true, 3, 9); Fitting(7, true, 3, 10);
        Pipe(8, false, 200, false, 5, 11); Pipe(9, false, 250, false, 6, 12); Pipe(10, false, 300, false, 7, 13);
        Head(11, 8); Head(12, 9); Head(13, 10);
        Fitting(17, true, 3, 18); Pipe(18, false, 150, false, 17, 19); Cap(19, 18);
        Check(Failure(Walk(3, () => true)) == "traversal_limit", "An expired traversal must not return a branch.");
        object straight = Walk(3);
        Defined(straight, 2000, new long[] { 3 }, new long[] { 11, 12, 13 });
        Check(Ids(straight, "FittingIds").Contains(4) && !Ids(straight, "FittingIds").Contains(19), "A capped vertical stub is excluded.");
        Check(Ids(straight, "DropIds").SetEquals(new long[] { 8, 9, 10, 18, 19 }), "Drops and the vertical stub are excluded.");
        Console.WriteLine("PASS: branch curve takeoffs, three sprinklers, drops and capped stub");

        graph.Clear();
        Main(1); Fitting(2, true, 1, 3); Pipe(3, true, 2000, true, 2, 4, 5);
        Fitting(4, true, 3, 6); Pipe(6, false, 200, false, 4, 7); Head(7, 6);
        Fitting(5, true, 3, 8); Pipe(8, true, 900, true, 5, 9, 10); Cap(9, 8);
        Fitting(10, true, 8, 11); Pipe(11, false, 180, false, 10, 12); Head(12, 11);
        Defined(Walk(8), 2900, new long[] { 3, 8 }, new long[] { 7, 12 });
        Console.WriteLine("PASS: branch side run shares the head count and length");

        graph.Clear();
        Main(1); Main(9); Fitting(2, true, 1, 9, 3); Pipe(3, false, 300, false, 2, 4); Fitting(4, false, 3, 5);
        Pipe(5, true, 800, false, 4, 6); Fitting(6, false, 5, 7);
        Pipe(7, false, 200, false, 6, 8); Head(8, 7);
        object single = Walk(5);
        Defined(single, 1100, new long[] { 3, 5 }, new long[] { 8 });
        Check(Ids(single, "DropIds").Contains(7) && Ids(single, "FittingIds").Contains(6), "A drop ends at the fitting on the horizontal branch.");
        graph.Clear();
        Main(1); Fitting(2, true, 1, 3); Pipe(3, false, 200, false, 2, 4); Head(4, 3);
        Check(Failure(Walk(3)) == "no_branch", "A vertical drop to a main is not a branch.");
        Console.WriteLine("PASS: single sprinkler horizontal branch with riser, and direct vertical drop");

        graph.Clear();
        Main(1); Main(2); Fitting(3, true, 1, 2, 4); Pipe(4, true, 500, false, 3, 5); Cap(5, 4);
        Defined(Walk(4), 500, new long[] { 4 }, Array.Empty<long>());
        graph.Clear();
        Main(1); Fitting(2, true, 1, 3); Pipe(3, true, 250, false, 2, 4, 5);
        Pipe(4, true, 300, false, 3, 5); Pipe(5, true, 500, false, 3, 4);
        Check(Failure(Walk(3)) == "branch_cycle", "The branch contains a cycle.");
        graph.Clear();
        Main(1); Main(2); Fitting(3, true, 1, 4); Pipe(4, true, 500, false, 3, 5); Fitting(5, true, 2, 4);
        Check(Failure(Walk(4)) == "multiple_main_connections", "Two physical main junctions must refuse branch sizing.");
        Console.WriteLine("PASS: one split-main tee, branch cycle and two main junctions");

        // Опуски с открытым концом (оросителя ещё нет) — это опуски, а не трубы ветки; горизонтальный открытый конец остаётся веткой.
        graph.Clear();
        Main(1); Fitting(2, true, 1, 3); Pipe(3, true, 2000, true, 2, 5, 6, 7, 8, 20);
        for (long i = 0; i < 4; i++)
        {
            Fitting(5 + i, true, 3, 10 + i);
            Pipe(10 + i, false, 200, false, 5 + i);
        }
        Defined(Walk(3), 2000, new long[] { 3 }, Array.Empty<long>());
        foreach (object result in new[] { Walk(3), Walk(3, null, new HashSet<long> { 10, 11, 12, 13 }) })
            Check(Ids(result, "DropIds").SetEquals(new long[] { 10, 11, 12, 13 }) && Ids(result, "PipeIds").SetEquals(new long[] { 3 }),
                "Open-ended vertical drops must be drops, not branch pipes.");
        Check(!Ids(Walk(3, null, new HashSet<long> { 3 }), "DropIds").Contains(3), "A horizontal pipe is never a planned drop.");
        Console.WriteLine("PASS: open-ended vertical drops are excluded from the branch pipes");
    }

    static void CheckPortGapLimit()
    {
        double Limit(double axisZ, double pipeGap, double height) =>
            (double)Call("Piping.PipeConnectionPlanner", "PortAxisLimitMm", axisZ, pipeGap, height);
        Check(Limit(1, 300, 1500) == 1500 && Limit(-0.9, 300, 1500) == 1500, "A vertical port axis must use heightMaxMm.");
        Check(Limit(0, 300, 1500) == 300 && Limit(0.7, 300, 1500) == 300 && Limit(0.5, 300, 1500) == 300,
            "A horizontal or slanted port axis must use pipeGapMm.");
        Check((double)Call("Piping.PipeConnectionPlanner", "PortGapMm", 300.0, 1500.0) == 1500, "Candidate reach is the larger limit.");
        Console.WriteLine("PASS: fitting port gap limit depends on the axis direction");
    }

    static int Main(string[] args)
    {
        try
        {
            folder = args[0]; Directory.CreateDirectory(folder);
            plugin = typeof(CableRecord).Assembly;
            CheckResizeConnectors();
            CheckBranchTopology();
            CheckPortGapLimit();
            Check(Call("ClashOperations", "SelectionNeeded", 500, 500, "view") == null, "The exact limit is allowed.");
            var guard = (Dictionary<string, object>)Call("ClashOperations", "SelectionNeeded", 501, 500, "view");
            Check((bool)guard["needsSelection"] && (int)guard["totalElements"] == 501, "Large views require selection.");
            double Limit(double seconds) => (double)Call("OperationBudget", "ConnectionLimitSec", seconds);
            Check(Limit(60) == 30 && Limit(20) == 20 && Limit(0.25) == 0.25 && Limit(0) == 0 && Limit(-1) == 0, "Connection deadline exceeds budget.");
            CheckPipeConnectionMath();
            CheckPipeSystemRules();
            CheckClashSpatialGrid();
            var breakdown = new Dictionary<string, object>();
            Call("JournalReviewOperations", "AddLengthBreakdown", breakdown, CableLengthRule.Bridge, 10.1, 1.2, 13.0, 0.25, 13.25);
            Check((string)breakdown["rule"] == "bridge" && (double)breakdown["roundedLengthM"] == 13.0 &&
                Equals(breakdown["beforeLineReserveM"], breakdown["roundedLengthM"]) &&
                (double)breakdown["finalLengthM"] == 13.25 && Math.Abs((double)breakdown["afterCoefficientM"] - 12.12) < 0.000001,
                "Length rule and intermediate values disagree.");
            breakdown.Clear();
            Call("JournalReviewOperations", "AddLengthBreakdown", breakdown, null, null, null, null, null, null);
            Check(breakdown.Count == 9 && breakdown.Values.All(value => value == null), "Unconfirmed length must not become zero.");
            Console.WriteLine("PASS: cable length origin, compatible aliases and null values");
            var power = plugin.GetType("ARBM.CableJournalExporter.Systems.Souye.SouyeElementParser")
                .GetMethod("ParsePowerText", BindingFlags.NonPublic | BindingFlags.Static);
            Check((double)power.Invoke(null, new object[] { "3 Вт" }) == 3, "SOUE text W");
            Check((double)power.Invoke(null, new object[] { "0,5 кВт" }) == 500, "SOUE text kW");
            Check((double)power.Invoke(null, new object[] { "0.5 KW" }) == 500, "SOUE Latin kW");
            foreach (string invalid in new[] { "100В 3Вт", "3", "3 V", "3 W 5 W" })
                Check(power.Invoke(null, new object[] { invalid }) == null, "Invalid SOUE power accepted: " + invalid);
            var grouping = plugin.GetType("PluginForRevit2022.Core.LineGrouping").GetMethod("TryParse", BindingFlags.NonPublic | BindingFlags.Static);
            object[] ParseGrouping(string text) { var a = new object[] { text, 0, 0 }; return new object[] { grouping.Invoke(null, a), a[1], a[2] }; }
            var parsed = ParseGrouping("СПС_АЛС.01.2");
            Check((bool)parsed[0] && (int)parsed[1] == 1 && (int)parsed[2] == 2, "Grouping 01.2");
            parsed = ParseGrouping("СПС_АЛС.1.2 ");
            Check((bool)parsed[0] && (int)parsed[1] == 1 && (int)parsed[2] == 2, "Grouping with space");
            Check(!(bool)ParseGrouping("АЛС.1")[0], "Grouping with two parts accepted");
            Check(!(bool)ParseGrouping("A.B.x.2")[0], "Grouping with non-numeric controller accepted");
            Check(!(bool)ParseGrouping(null)[0] && !(bool)ParseGrouping("  ")[0], "Empty grouping accepted");
            var sameComments = plugin.GetType("PluginForRevit2022.Core.CommentsKey").GetMethod("Same", BindingFlags.NonPublic | BindingFlags.Static);
            bool Same(string a, string b) => (bool)sameComments.Invoke(null, new object[] { a, b });
            Check(Same(" A ", "a") && Same(null, "") && !Same("A B", "A  B") && !Same("A", "B"), "Comments comparison rule");
            var account = new PluginForRevit2022.Core.MarkingAccount();
            account.Families.Add(new PluginForRevit2022.Core.FamilySetting { Name = "test", Aps = true, Zkps = false });
            var patchType = plugin.GetType("PluginForRevit2022.Core.FamilySettingPatch");
            var patch = Activator.CreateInstance(patchType, true);
            patchType.GetProperty("Name").SetValue(patch, "test");
            patchType.GetProperty("Bco").SetValue(patch, "X");
            patchType.GetMethod("Apply").Invoke(patch, new object[] { account });
            Check(account.Families.Single().Aps && account.Families.Single().Zkps == false &&
                account.Families.Single().Bco == "X", "Partial marking settings lost flags");
            patchType.GetProperty("HasZkps").SetValue(patch, true);
            patchType.GetMethod("Apply").Invoke(patch, new object[] { account });
            Check(account.Families.Single().Zkps == null, "Explicit null did not reset ZKPS");
            var oldProfile = (PluginForRevit2022.Core.MarkingAccount)Call("MarkingSettings", "ParseSettings",
                "{\"Families\":[],\"Journal\":{\"ApsPercent\":12}}", "smoke", false, false);
            var reportProperty = oldProfile.GetType().GetProperty("ReadReport", BindingFlags.NonPublic | BindingFlags.Instance);
            object readReport = reportProperty.GetValue(oldProfile);
            var defaults = (List<string>)readReport.GetType().GetProperty("Defaults").GetValue(readReport);
            Check(oldProfile.SchemaVersion == 1 && oldProfile.Journal.SouyePercent == 40 &&
                defaults.Contains("Journal.SouyePercent → 40") && !defaults.Any(item => item.StartsWith("Journal.ApsPercent") ||
                    item.StartsWith("SchemaVersion →") || item.StartsWith("Version →")), "Legacy profile defaults exclude version metadata");
            string profile = Path.Combine(folder, "newer-profile.json");
            const string newerJson = "{\"SchemaVersion\":99,\"Families\":[],\"Journal\":{\"SouyePercent\":45},\"future\":true}";
            File.WriteAllText(profile, newerJson);
            var newerProfile = (PluginForRevit2022.Core.MarkingAccount)Call("MarkingSettings", "ParseSettings", newerJson, "smoke", false, false);
            object newerReport = reportProperty.GetValue(newerProfile);
            Check(newerProfile.SchemaVersion == 99 && newerProfile.Journal.SouyePercent == 45 &&
                newerReport.GetType().GetProperty("Status").GetValue(newerReport).ToString() == "Newer", "Read newer profile");
            bool blocked = false;
            try { Call("MarkingSettings", "WriteFile", profile, oldProfile); }
            catch (InvalidOperationException ex) { blocked = ex.Message.Contains("схема 99"); }
            Check(blocked && File.ReadAllText(profile) == newerJson, "Newer profile was overwritten");
            try
            {
                Call("MarkingSettings", "ParseSettings", "{\"Families\":[],\"Journal\":null}", "smoke", true, false);
                throw new Exception("Corrupt project profile accepted");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("Corrupt") && ex.Message.Contains("Journal"), "Corrupt profile details"); }
            Console.WriteLine("PASS: profile defaults, newer profile read only, and corrupt project field");
            ExcelPackage.License.SetNonCommercialPersonal("ARBM");
            string source = Path.Combine(folder, "report.xml");
            File.WriteAllText(source, "<exchange units='m'><clashtest name='Test'><clashresult name='Conflict1' guid='id-1' status='new'/></clashtest></exchange>");
            var update = new Dictionary<string, object> { ["reportPaths"] = new[] { source }, ["action"] = "update", ["key"] = "id-1", ["status"] = "Fixed", ["changes"] = new Dictionary<string, object> { ["comment"] = "done" } };
            var preview = Manage(update);
            Check((bool)preview["dryRun"], "Update default must be dryRun");
            Check(!File.Exists(source + ".aerbim.json") && !Directory.Exists(source + ".aerbim.json.images"), "Preview wrote sidecars/images");
            update["dryRun"] = false; Manage(update);
            var list = Manage(new Dictionary<string, object> { ["reportPaths"] = new[] { source } });
            Check((int)list["total"] == 1, "List count");
            var items = (List<Dictionary<string, object>>)list["items"];
            Check((string)items[0]["status"] == "Fixed" && (string)items[0]["comment"] == "done", "Status/comment not saved");
            Check(!(bool)items[0]["hasScreenshot"], "Screenshot became mandatory");
            string xlsx = Path.Combine(folder, "report.xlsx");
            var export = new Dictionary<string, object> { ["reportPaths"] = new[] { source }, ["action"] = "export", ["savePath"] = xlsx };
            Manage(export); Check(!File.Exists(xlsx), "Export preview wrote a file");
            export["dryRun"] = false; Manage(export); Check(File.Exists(xlsx), "Actual export missing");
            byte[] old = File.ReadAllBytes(xlsx);
            try { Manage(export); throw new Exception("Overwrite without permission"); } catch (IOException) { }
            Check(File.ReadAllBytes(xlsx).SequenceEqual(old), "Existing output damaged");
            update["changes"] = new Dictionary<string, object> { ["comment"] = "" }; Manage(update);
            items = (List<Dictionary<string, object>>)Manage(new Dictionary<string, object> { ["reportPaths"] = new[] { source } })["items"];
            Check((string)items[0]["comment"] == "", "Explicit comment clear failed");
            try { Manage(new Dictionary<string, object> { ["reportPaths"] = new[] { source }, ["action"] = "update", ["key"] = "absent" }); throw new Exception("Unknown clash key accepted"); } catch (ArgumentException) { }
            Check(!Directory.GetFiles(folder, "*.png").Any(), "Optional screenshot unexpectedly created");
            Console.WriteLine("PASS: report MCP list/update/export, dryRun, optional image, overwrite guard and optional-image behaviour");

            var records = new List<CableRecord> { new CableRecord { StartPoint = "A", EndPoint = "B", Length = "10", CableType = "Brand", CableCategory = "Cores", InstallationLengths = new CableInstallationLengths(7, 3) } };
            using (var book = new ExcelPackage())
            {
                var sheet = book.Workbook.Worksheets.Add("Полный КЖ");
                sheet.Cells[2, 2].Value = "A"; sheet.Cells[2, 3].Value = "B"; sheet.Cells[2, 4].Value = 7;
                sheet.Cells[2, 7].Value = 3; sheet.Cells[2, 8].Value = "Brand"; sheet.Cells[2, 9].Value = "Cores"; sheet.Cells[2, 10].Value = 10;
                Dictionary<string, object> Compare(bool aps = false) => (Dictionary<string, object>)Call("JournalReviewOperations", "CompareRows", sheet, records, 0.01, aps);
                Check((bool)Compare()["ok"], "Equal journal rejected");
                const string range = "M2.7.BTH.1.95...98(3.16)";
                records[0].StartPoint = range;
                sheet.Cells[2, 2].Value = "M2.7.BTH.1.95..98(3.16)";
                Check((bool)Compare(aps: true)["ok"], "Legacy APS range Excel label did not match the model");
                Check(!(bool)Compare()["ok"], "Legacy APS normalization affected another system");
                sheet.Cells[2, 2].Value = "M2.7.BTH.1.95..97(3.16)";
                Check(!(bool)Compare(aps: true)["ok"], "Changed range width matched silently");
                var apsPreview = (Dictionary<string, object>)Call("CableJournalOperations", "Row", records[0]);
                Check((string)apsPreview["startPoint"] == range, "MCP preview changed the complete APS range label");
                records[0].StartPoint = "A";
                sheet.Cells[2, 2].Value = "A";
                sheet.Cells[2, 4].Value = 6; Check(!(bool)Compare()["ok"], "Installation difference missed");
                sheet.Cells[2, 4].Value = 7; sheet.Cells[2, 10].Value = "bad"; Check(!(bool)Compare()["ok"], "Invalid numeric length accepted");
                sheet.Cells[2, 10].Value = 10; sheet.Cells[2, 8].Value = "Other"; Check(!(bool)Compare()["ok"], "Cable type difference missed");
                sheet.Cells[2, 8].Value = "Brand"; sheet.Cells[2, 2].Value = "Renamed"; Check((int)Compare()["missingInExcelCount"] == 1, "Renamed device matched silently");
                sheet.Cells[2, 2].Value = "A"; records.Add(new CableRecord { StartPoint = "A", EndPoint = "B", Length = "10" });
                Check(!(bool)Compare()["ok"], "Ambiguous model endpoints matched"); records.RemoveAt(1);
                sheet.Cells[2, 1, 2, 13].Copy(sheet.Cells[3, 1, 3, 13]); Check(!(bool)Compare()["ok"], "Duplicate Excel endpoints missed");
                sheet.Cells[3, 1, 3, 13].Clear(); Check((bool)Compare()["ok"], "Empty formatted row counted as cable");

                var failureType = plugin.GetType("PluginForRevit2022.Core.TunnelFailure", true);
                object failure = Activator.CreateInstance(failureType, true);
                failureType.GetProperty("FromDeviceId").SetValue(failure, 31L);
                failureType.GetProperty("ToDeviceId").SetValue(failure, 32L);
                failureType.GetProperty("Reason").SetValue(failure, "to_has_no_reachable_shaft_port");
                var partial = new CableRecord { StartPoint = "C", EndPoint = "D", Length = "" };
                typeof(CableRecord).GetProperty("RouteFailure", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(partial, failure);
                records.Add(partial);
                var absentPartial = Compare();
                Check((bool)absentPartial["ok"] && (int)absentPartial["notCheckedCount"] == 1, "Missing partial row counted as discrepancy");
                sheet.Cells[3, 2].Value = "C"; sheet.Cells[3, 3].Value = "D";
                var withPartial = Compare();
                Check((bool)withPartial["ok"] && (int)withPartial["notCheckedCount"] == 1, "Blank partial length counted as discrepancy");
                var details = ((List<Dictionary<string, object>>)withPartial["notChecked"])[0];
                Check((string)details["routeStatus"] == "unconfirmed" && details["lengthMeters"] == null &&
                    (long)details["fromDeviceId"] == 31L && (long)details["toDeviceId"] == 32L, "Partial diagnostics lost in MCP");
                var partialPreview = (Dictionary<string, object>)Call("CableJournalOperations", "Row", partial);
                Check((string)partialPreview["routeStatus"] == "unconfirmed" && partialPreview["lengthMeters"] == null &&
                    (string)partialPreview["reason"] == "to_has_no_reachable_shaft_port", "Partial MCP row lost status, null length or reason");
            }
            Console.WriteLine("PASS: journal comparison exact/changed/renamed/duplicate/ambiguous/invalid rows");

            var report = new Dictionary<string, object> { ["ok"] = false, ["checks"] = new[] { new Dictionary<string, object> { ["check"] = "routes", ["issues"] = new[] { new Dictionary<string, object> { ["id"] = 123, ["message"] = "Разрыв" } } } } };
            string json = Path.Combine(folder, "checks.json"), excel = Path.Combine(folder, "checks.xlsx");
            Call("ProjectCheckOperations", "Write", json, report, false);
            Check(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(json)) != null, "Invalid check JSON");
            Call("ProjectCheckOperations", "Write", excel, report, false);
            using (var book = new ExcelPackage(new FileInfo(excel))) Check(book.Workbook.Worksheets["Проверки"].Cells.Any(c => c.Text == "123"), "Element ID lost in check Excel");
            try { Call("DiagnosticFiles", "Target", json, ".json", false); throw new Exception("Existing target accepted"); } catch (IOException) { }
            try { Call("DiagnosticFiles", "Target", Path.Combine(folder, "file.txt"), ".json", false); throw new Exception("Wrong extension accepted"); } catch (ArgumentException) { }
            string csv = Path.Combine(folder, "guarded.csv");
            byte[] baseline = new byte[] { 1, 2, 3 };
            File.WriteAllBytes(csv, baseline);
            try { Call("DiagnosticFiles", "ExportTarget", csv, "path", false, new[] { ".csv", ".txt" }); throw new Exception("Existing CSV accepted"); } catch (IOException) { }
            try { Call("DiagnosticFiles", "WriteAtomic", csv, new byte[] { 5 }, false); throw new Exception("Late overwrite accepted"); } catch (IOException) { }
            Check(File.ReadAllBytes(csv).SequenceEqual(baseline), "Unapproved overwrite altered target");
            Check((string)Call("DiagnosticFiles", "ExportTarget", csv, "path", true, new[] { ".csv", ".txt" }) == csv, "Allowed CSV rejected");
            Call("DiagnosticFiles", "WriteAtomic", csv, new byte[] { 6 }, true);
            Check(File.ReadAllBytes(csv).SequenceEqual(new byte[] { 6 }), "Atomic replacement failed");
            try { Call("DiagnosticFiles", "ExportTarget", Path.Combine(folder, "absent", "file.csv"), "path", false, new[] { ".csv" }); throw new Exception("Missing folder accepted"); } catch (DirectoryNotFoundException) { }
            Check(!Directory.GetFiles(folder, ".aerbim-*").Any(), "Temporary file leaked");
            Console.WriteLine("PASS: file export validation, late overwrite rejection and atomic replacement");
            Console.WriteLine("PASS: combined check JSON/XLSX retain IDs and protect output files");
            CheckAnnotationLayout();
            CheckAnnotationArrangeChoice();
            CheckAnnotationProfiles();
            Console.WriteLine("Output: " + folder);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
