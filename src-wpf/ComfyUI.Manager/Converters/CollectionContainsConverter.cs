using System;
using System.Collections;
using System.Globalization;
using System.Windows.Data;

namespace ComfyUI.Manager.Converters;

/// <summary>
/// v1.0.0.x (2026-09-17):ModelMarketplace 多选 chip 选中态判定 ——
/// values[0]=chip item(values[0] 通常是 enum 值或 POCO 实例),values[1]=ObservableCollection 引用,
/// 集合包含 item → true。ConvertBack 不支持(Marketplace chip 多选用 Click handler 改 VM,
/// 不走 binding 双向同步,跟 v0.6.22 单选 enum chip 走 IsChecked 双向绑不同)。
/// 多选 vs 单选区别:多选 chip 视觉绑 (item ∈ KindFilters);单选 chip 视觉绑 (item == ActiveX)。
/// </summary>
public sealed class CollectionContainsConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values is null || values.Length < 2) return false;
        if (values[0] is null || values[1] is null) return false;

        var item = values[0];
        if (values[1] is not IEnumerable collection) return false;

        foreach (var candidate in collection)
        {
            if (candidate is null) continue;
            if (Equals(candidate, item)) return true;
        }
        return false;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException(
            "CollectionContainsConverter 不支持 ConvertBack —— 多选 chip 用 Click handler 改 VM,不走 binding 双向同步");
}
