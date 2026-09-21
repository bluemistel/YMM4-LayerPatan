using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Windows;
using HarmonyLib;
using LayerPatan.Core;
using LayerPatan.Services;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.Settings;

namespace LayerPatan.Integration;

/// <summary>
/// YMM4 のタイムラインは全箇所で「レイヤー番号 × レイヤーの高さ」で行の位置を計算している。
/// これを「畳んだフォルダを詰めた行番号 × 高さ」に差し替えるパッチ群。
///
/// ・位置の出力側 (アイテム・レイヤー名・区切り線・空白・グループ制御の帯) は各 ViewModel の Top/Height を差し替える
/// ・位置の入力側 (クリック・ドロップ位置 → レイヤー番号) は IL 中の「y / 高さ」「レイヤー × 高さ」を置き換える
/// ・アイテムのドラッグ移動は「何行動いたか」ではなく「どのレイヤーの行に来たか」でレイヤー差を求め直す
///
/// どれかが YMM4 の更新で当たらなくなった場合は、パッチを全て外して折り畳みを無効にする (表示が壊れるより安全)。
/// </summary>
internal static class PatchInstaller
{
    const string HarmonyId = "jp.layerpatan.timeline-folders";
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    static readonly Assembly Ymm = typeof(Timeline).Assembly;
    static Harmony? harmony;
    static readonly List<string> applied = [];
    static readonly List<string> failed = [];
    static int transpiledSites;

    public static bool IsInstalled { get; private set; }

    public static string Summary => IsInstalled
        ? $"{applied.Count} 箇所 + 座標変換 {transpiledSites} 箇所"
        : $"無効 ({string.Join(", ", failed)})";

    static Type TypeOf(string name) =>
        Ymm.GetType("YukkuriMovieMaker.ViewModels." + name) ?? throw new MissingMemberException(name);

    static HarmonyMethod Hm(string name) => new(typeof(PatchInstaller).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!);

    public static void Install()
    {
        if (IsInstalled)
            return;
        harmony = new Harmony(HarmonyId);

        // 必須: どれか1つでも失敗したら折り畳みは使わない
        var required = new (string Name, Action Apply)[]
        {
            ("アイテムの位置", () =>
            {
                var t = TypeOf("TimelineItemViewModel");
                Patch(t.GetProperty("Top")!.GetSetMethod(true)!, prefix: Hm(nameof(ItemTopPrefix)), postfix: Hm(nameof(ItemTopPostfix)));
                Patch(t.GetProperty("Height")!.GetSetMethod(true)!, prefix: Hm(nameof(ItemHeightPrefix)));
                itemUpdateHeight = t.GetMethod("UpdateItemHeight", Inst) ?? throw new MissingMethodException("UpdateItemHeight");
            }),
            ("レイヤー名の位置", () =>
            {
                var t = TypeOf("TimelineLayerLabelItemViewModel");
                Patch(t.GetConstructors(Inst).Single(), prefix: Hm(nameof(LabelCtorPrefix)));
                Patch(t.GetProperty("Top")!.GetSetMethod(true)!, prefix: Hm(nameof(LabelTopPrefix)));
                Patch(t.GetProperty("Height")!.GetSetMethod(true)!, prefix: Hm(nameof(LabelHeightPrefix)));
            }),
            ("区切り線の位置", () =>
            {
                var t = TypeOf("TimelineLayerLineViewModel");
                Patch(t.GetConstructors(Inst).Single(), prefix: Hm(nameof(LineCtorPrefix)));
                Patch(t.GetProperty("Top")!.GetSetMethod(true)!, prefix: Hm(nameof(LineTopPrefix)));
                Patch(t.GetProperty("Height")!.GetSetMethod(true)!, prefix: Hm(nameof(LineHeightPrefix)));
            }),
            ("行数", () =>
            {
                var method = AllMethods(TypeOf("TimelineViewModel")).FirstOrDefault(m => m.Name.Contains("ComputeMaxLayerCount"))
                    ?? throw new MissingMethodException("ComputeMaxLayerCount");
                Patch(method, postfix: Hm(nameof(MaxLayerCountPostfix)));
            }),
            ("ドラッグ移動", () =>
            {
                var vm = TypeOf("TimelineItemViewModel");
                Patch(vm.GetMethod("GetDeltaFrameAndLayer", BindingFlags.Static | BindingFlags.NonPublic)!, postfix: Hm(nameof(DeltaPostfix)));
                var view = Ymm.GetType("YukkuriMovieMaker.Views.TimelineItemView") ?? throw new MissingMemberException("TimelineItemView");
                Patch(view.GetMethod("OnMouseMove", Inst, [typeof(System.Windows.Input.MouseEventArgs)])!, prefix: Hm(nameof(ItemViewMouseMovePrefix)), finalizer: Hm(nameof(ItemViewMouseMoveFinalizer)));
            }),
            ("アイテム追加の位置", () =>
            {
                // 右クリック→アイテム追加、ファイル・キャラクター・テンプレート・セリフの追加位置はこのコンバーターで決まる
                var t = Ymm.GetType("YukkuriMovieMaker.Views.Converters.AddItemCommandParameterConverterBase") ?? throw new MissingMemberException("AddItemCommandParameterConverterBase");
                Patch(t.GetMethod("GetTimelinePosition", BindingFlags.Static | BindingFlags.NonPublic)!, postfix: Hm(nameof(AddPositionPostfix)));
            }),
            ("座標→レイヤー変換", () =>
            {
                foreach (var name in new[] { "MainViewModel", "TimelineViewModel" })
                {
                    foreach (var method in AllMethods(TypeOf(name)))
                    {
                        if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() is null)
                            continue;
                        if (CountSites(PatchProcessor.GetOriginalInstructions(method)) == 0)
                            continue;
                        harmony!.Patch(method, transpiler: Hm(nameof(LayerHeightTranspiler)));
                    }
                }
                if (transpiledSites == 0)
                    throw new MissingMethodException("レイヤー座標の変換箇所が見つかりません");
            }),
        };

        // 任意: 失敗しても見た目が少しずれるだけ
        var optional = new (string Name, Action Apply)[]
        {
            ("空白の位置", () =>
            {
                var t = TypeOf("TimelineItemSpaceViewModel");
                Patch(t.GetProperty("Top")!.GetGetMethod()!, postfix: Hm(nameof(SpaceTopPostfix)));
                Patch(t.GetProperty("Height")!.GetGetMethod()!, postfix: Hm(nameof(SpaceHeightPostfix)));
            }),
            ("アイテムまでスクロール", () =>
            {
                var t = TypeOf("TimelineViewModel");
                Patch(t.GetMethod("ScrollToItem", Inst, [typeof(IItem)])!, postfix: Hm(nameof(ScrollToItemPostfix)));
            }),
            ("グループ制御の帯", () =>
            {
                var t = TypeOf("TimelineItemBackgroundViewModel");
                Patch(t.GetProperty("Top")!.GetGetMethod()!, postfix: Hm(nameof(BackgroundTopPostfix)));
                Patch(t.GetProperty("Height")!.GetGetMethod()!, postfix: Hm(nameof(BackgroundHeightPostfix)));
            }),
        };

        foreach (var (name, apply) in required)
        {
            try
            {
                apply();
                applied.Add(name);
            }
            catch (Exception ex)
            {
                failed.Add(name);
                Log.Write($"パッチ失敗 ({name}): {ex}");
            }
        }
        if (failed.Count > 0)
        {
            // 中途半端に当たると行とクリック位置がずれるので、全部外す
            harmony.UnpatchAll(HarmonyId);
            applied.Clear();
            return;
        }
        foreach (var (name, apply) in optional)
        {
            try
            {
                apply();
                applied.Add(name);
            }
            catch (Exception ex)
            {
                Log.Write($"パッチ失敗 ({name}): {ex}");
            }
        }
        IsInstalled = true;
    }

    /// <summary>診断用: get_LayerHeight を使っている箇所と、置き換え対象になったかどうか。</summary>
    internal static IEnumerable<string> DescribeLayerHeightUsages()
    {
        foreach (var name in new[] { "MainViewModel", "TimelineViewModel" })
        {
            foreach (var method in AllMethods(TypeOf(name)))
            {
                if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() is null)
                    continue;
                var code = PatchProcessor.GetOriginalInstructions(method);
                for (var i = 1; i < code.Count; i++)
                {
                    if (!IsLayerHeight(code[i]))
                        continue;
                    var kind = IsDivSite(code, i) ? "y→layer" : IsMulSite(code, i) ? "layer→y" : "未対応: " + string.Join(" ", code.Skip(i + 1).Take(4).Select(c => c.opcode.Name));
                    yield return $"{method.DeclaringType?.Name}.{method.Name}: {kind}";
                }
            }
        }
    }

    static void Patch(MethodBase method, HarmonyMethod? prefix = null, HarmonyMethod? postfix = null, HarmonyMethod? finalizer = null) =>
        harmony!.Patch(method, prefix: prefix, postfix: postfix, finalizer: finalizer);

    static IEnumerable<MethodInfo> AllMethods(Type type)
    {
        foreach (var method in type.GetMethods(All))
            yield return method;
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (nested.ContainsGenericParameters)
                continue;
            foreach (var method in AllMethods(nested))
                yield return method;
        }
    }

    static LayerLayout Layout(Timeline? timeline) => TimelineHost.LayoutOf(timeline);

    static int Height => TimelineHost.LayerHeight;

    // ───────────────────────── 反射アクセス (型ごとにキャッシュ) ─────────────────────────

    static readonly Dictionary<(Type, string), MemberInfo?> members = [];

    static object? Get(object instance, string name)
    {
        var key = (instance.GetType(), name);
        if (!members.TryGetValue(key, out var member))
        {
            member = (MemberInfo?)instance.GetType().GetProperty(name, Inst) ?? instance.GetType().GetField(name, Inst);
            members[key] = member;
        }
        return member switch
        {
            PropertyInfo p => p.GetValue(instance),
            FieldInfo f => f.GetValue(instance),
            _ => null,
        };
    }

    // ───────────────────────── アイテム ─────────────────────────

    static MethodInfo? itemUpdateHeight;
    [ThreadStatic] static bool updatingHeight;

    /// <summary>
    /// 畳んだフォルダの中のアイテムの高さ。YMM4 の描画は「高さ - 4」「さらに -1」で矩形を作るので 5 未満だと例外になる。
    /// フォルダの行の下端に細い帯として並べ、畳んでいても中身のタイミングが分かるようにする。
    /// </summary>
    const double CollapsedItemHeight = 6;

    static void ItemTopPrefix(object __instance, ref double value)
    {
        if (Get(__instance, "Item") is not IItem item)
            return;
        var layout = Layout(Get(__instance, "timeline") as Timeline);
        if (layout.IsIdentity)
            return;
        value = layout.IsHidden(item.Layer)
            ? layout.LayerToY(item.Layer, Height) + Height - CollapsedItemHeight
            : layout.LayerToY(item.Layer, Height);
    }

    /// <summary>レイヤーが変わったときは Top しか再計算されないので、高さ (詰めた行は 0) も合わせる。</summary>
    static void ItemTopPostfix(object __instance)
    {
        if (updatingHeight || itemUpdateHeight is null)
            return;
        updatingHeight = true;
        try
        {
            itemUpdateHeight.Invoke(__instance, null);
        }
        finally
        {
            updatingHeight = false;
        }
    }

    static void ItemHeightPrefix(object __instance, ref double value)
    {
        if (Get(__instance, "Item") is IItem item && Layout(Get(__instance, "timeline") as Timeline).IsHidden(item.Layer))
            value = CollapsedItemHeight;
    }

    // ───────────────────────── レイヤー名・区切り線 ─────────────────────────

    sealed class RowOwner(Timeline timeline, int layer)
    {
        public Timeline Timeline { get; } = timeline;
        public int Layer { get; } = layer;
    }

    static readonly ConditionalWeakTable<object, RowOwner> rowOwners = new();

    /// <summary>
    /// パッチより前に作られていた行 (起動直後のタイムライン) を登録する。
    /// YMM4 はレイヤー名・区切り線を 0 番から順に追加するので、一覧の位置 = レイヤー番号。
    /// </summary>
    internal static void RegisterExistingRows(object? timelineViewModel)
    {
        if (TimelineViewModelAccess.TimelineOf(timelineViewModel) is not { } timeline)
            return;
        foreach (var name in new[] { "LayerLabels", "LayerLines" })
        {
            if (Get(timelineViewModel!, name) is not System.Collections.IList rows)
                continue;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i] is { } row && !rowOwners.TryGetValue(row, out _))
                    rowOwners.AddOrUpdate(row, new RowOwner(timeline, i));
            }
        }
    }

    // コンストラクタ内で最初の Top/Height が設定されるので、本体より前 (prefix) で持ち主を登録する
    static void LabelCtorPrefix(object __instance, Timeline timeline, int layer) => rowOwners.AddOrUpdate(__instance, new RowOwner(timeline, layer));

    static void LineCtorPrefix(object __instance, Timeline timeline, int layer) => rowOwners.AddOrUpdate(__instance, new RowOwner(timeline, layer));

    static void RowTop(object instance, ref double value)
    {
        if (!rowOwners.TryGetValue(instance, out var owner))
            return;
        var layout = Layout(owner.Timeline);
        if (!layout.IsIdentity)
            value = layout.LayerToY(owner.Layer, Height);
    }

    static void RowHeight(object instance, ref double value)
    {
        if (rowOwners.TryGetValue(instance, out var owner) && Layout(owner.Timeline).IsHidden(owner.Layer))
            value = 0;
    }

    static void LabelTopPrefix(object __instance, ref double value) => RowTop(__instance, ref value);

    static void LabelHeightPrefix(object __instance, ref double value) => RowHeight(__instance, ref value);

    static void LineTopPrefix(object __instance, ref double value) => RowTop(__instance, ref value);

    static void LineHeightPrefix(object __instance, ref double value) => RowHeight(__instance, ref value);

    /// <summary>レイヤー名などを作る行数。詰めた分だけ多く作らないと下の方のレイヤーが表示されない。</summary>
    static void MaxLayerCountPostfix(ref int __result) => __result = Math.Min(1000, __result + Layout(null).HiddenCount);

    // ───────────────────────── 空白・グループ制御の帯 ─────────────────────────

    static void SpaceTopPostfix(object __instance, ref double __result)
    {
        if (Get(__instance, "RightItem") is IItem item && Layout(null) is { IsIdentity: false } layout)
            __result = layout.LayerToY(item.Layer, Height);
    }

    static void SpaceHeightPostfix(object __instance, ref double __result)
    {
        if (Get(__instance, "RightItem") is IItem item && Layout(null).IsHidden(item.Layer))
            __result = 0;
    }

    static void BackgroundTopPostfix(object __instance, ref double __result)
    {
        if (Get(__instance, "Item") is IItem item && Layout(Get(__instance, "timeline") as Timeline) is { IsIdentity: false } layout)
            __result = layout.LayerToY(item.Layer, Height) + 4.0;
    }

    static void BackgroundHeightPostfix(object __instance, ref double __result)
    {
        if (Get(__instance, "Item") is not GroupItem item || Layout(Get(__instance, "timeline") as Timeline) is not { IsIdentity: false } layout)
            return;
        var top = layout.LayerToY(item.Layer, Height);
        var bottom = layout.LayerToY(item.Layer + item.GroupRange + 1, Height);
        __result = Math.Max(0, bottom - top - 4.0);
    }

    // ───────────────────────── アイテム追加の位置 ─────────────────────────

    static void AddPositionPostfix(object[] __0, ref ValueTuple<int, int> __result)
    {
        if (__0.Length >= 3 && __0[0] is Point point && __0[2] is int layerHeight && Layout(null) is { IsIdentity: false } layout)
            __result.Item2 = layout.YToLayer(point.Y, layerHeight);
    }

    // ───────────────────────── アイテムまでスクロール ─────────────────────────

    /// <summary>元の処理はレイヤー番号と行番号を混ぜて比べるので、縦方向だけ行番号で計算し直す。</summary>
    static void ScrollToItemPostfix(object __instance, IItem item)
    {
        var layout = Layout(TimelineViewModelAccess.TimelineOf(__instance));
        if (layout.IsIdentity || TimelineViewModelAccess.GetViewport(__instance) is not { } viewport)
            return;
        double h = Height;
        var row = layout.RowOf(item.Layer);
        var topRow = (int)(viewport.Y / h);
        var bottomRow = Math.Max(topRow, (int)((viewport.Y + viewport.Height) / h) - 1);
        double? y = row < topRow ? row * h : row > bottomRow ? (row - (bottomRow - topRow)) * h : null;
        if (y is { } top)
            TimelineViewModelAccess.SetViewport(__instance, new Rect(new Point(viewport.X, Math.Max(0, top)), viewport.Size));
    }

    // ───────────────────────── ドラッグ移動 ─────────────────────────

    [ThreadStatic] static IItem? draggingItem;

    static void ItemViewMouseMovePrefix(object __instance)
    {
        draggingItem = (__instance as FrameworkElement)?.DataContext is { } vm ? Get(vm, "Item") as IItem : null;
    }

    static Exception? ItemViewMouseMoveFinalizer(Exception? __exception)
    {
        draggingItem = null;
        return __exception;
    }

    static void DeltaPostfix(object __0, ref ValueTuple<int, int> __result)
    {
        if (draggingItem is not { } item)
            return;
        var layout = Layout(null);
        if (layout.IsIdentity)
            return;
        if (Get(__0, "StartPoint") is not Point start || Get(__0, "Delta") is not Vector delta)
            return;
        __result.Item2 = layout.LayerDelta(item.Layer, start.Y, delta.Y, Height);
    }

    // ───────────────────────── 座標 ⇔ レイヤー変換の IL 置き換え ─────────────────────────

    static readonly MethodInfo GetLayerHeight = typeof(YMMSettings).GetProperty(nameof(YMMSettings.LayerHeight))!.GetGetMethod()!;

    /// <summary>「y / (double)高さ を int に」「レイヤー × 高さ」の箇所を数える。</summary>
    static int CountSites(IList<CodeInstruction> code)
    {
        var count = 0;
        for (var i = 1; i < code.Count; i++)
        {
            if (IsDivSite(code, i) || IsMulSite(code, i))
                count++;
        }
        return count;
    }

    static bool IsLayerHeight(CodeInstruction ci) => (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo m && m == GetLayerHeight;

    static bool IsSettingsDefault(CodeInstruction ci) => ci.opcode == OpCodes.Call && ci.operand is MethodInfo { Name: "get_Default" } m && m.DeclaringType == typeof(YukkuriMovieMaker.Plugin.SettingsBase<YMMSettings>);

    // [get_Default][get_LayerHeight][conv.r8][div][conv.i4]  :  double y → int layer
    static bool IsDivSite(IList<CodeInstruction> code, int i) =>
        i + 3 < code.Count && IsSettingsDefault(code[i - 1]) && IsLayerHeight(code[i])
        && code[i + 1].opcode == OpCodes.Conv_R8 && code[i + 2].opcode == OpCodes.Div && code[i + 3].opcode == OpCodes.Conv_I4
        && NoLabels(code, i, i + 3);

    // [get_Default][get_LayerHeight][mul]  :  int layer → int y
    static bool IsMulSite(IList<CodeInstruction> code, int i) =>
        i + 1 < code.Count && IsSettingsDefault(code[i - 1]) && IsLayerHeight(code[i]) && code[i + 1].opcode == OpCodes.Mul
        && NoLabels(code, i, i + 1);

    static bool NoLabels(IList<CodeInstruction> code, int from, int to)
    {
        for (var k = from; k <= to; k++)
        {
            if (code[k].labels.Count > 0 || code[k].blocks.Count > 0)
                return false;
        }
        return true;
    }

    static IEnumerable<CodeInstruction> LayerHeightTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        for (var i = 1; i < code.Count; i++)
        {
            if (IsDivSite(code, i))
            {
                code[i - 1].opcode = OpCodes.Call;
                code[i - 1].operand = typeof(PatchInstaller).GetMethod(nameof(YToLayer), BindingFlags.Static | BindingFlags.NonPublic);
                code.RemoveRange(i, 4);
                transpiledSites++;
            }
            else if (IsMulSite(code, i))
            {
                code[i - 1].opcode = OpCodes.Call;
                code[i - 1].operand = typeof(PatchInstaller).GetMethod(nameof(LayerToY), BindingFlags.Static | BindingFlags.NonPublic);
                code.RemoveRange(i, 2);
                transpiledSites++;
            }
        }
        return code;
    }

    static int YToLayer(double y) => Layout(null).YToLayer(y, Height);

    static int LayerToY(int layer) => (int)Layout(null).LayerToY(layer, Height);
}
