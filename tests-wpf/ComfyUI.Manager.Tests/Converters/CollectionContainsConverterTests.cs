using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using ComfyUI.Manager.Converters;
using ComfyUI.Manager.Models;
using Xunit;

namespace ComfyUI.Manager.Tests.Converters;

/// <summary>
/// v1.0.0.x (2026-09-17):钉住 CollectionContainsConverter ——
/// ModelMarketplace kind chips 多选用,values[0]=chip item (ModelKind enum),
/// values[1]=VM.KindFilters ObservableCollection<ModelKind>。
/// 集合包含 item → true。
/// </summary>
public class CollectionContainsConverterTests
{
    private readonly CollectionContainsConverter _converter = new();

    [Fact]
    public void Convert_ItemInCollection_ReturnsTrue()
    {
        var collection = new ObservableCollection<ModelKind> { ModelKind.Checkpoint, ModelKind.LORA };
        var values = new object[] { ModelKind.LORA, collection };

        var result = _converter.Convert(values, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.True((bool)result);
    }

    [Fact]
    public void Convert_ItemNotInCollection_ReturnsFalse()
    {
        var collection = new ObservableCollection<ModelKind> { ModelKind.Checkpoint, ModelKind.LORA };
        var values = new object[] { ModelKind.VAE, collection };

        var result = _converter.Convert(values, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.False((bool)result);
    }

    [Fact]
    public void Convert_ItemInCollection_PlainList_AlsoWorks()
    {
        // 兼容 List<T>、IEnumerable 任何实现,不只是 ObservableCollection
        var collection = new List<ModelKind> { ModelKind.Checkpoint };
        var values = new object[] { ModelKind.Checkpoint, collection };

        var result = _converter.Convert(values, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.True((bool)result);
    }

    [Fact]
    public void Convert_NullFirstValue_ReturnsFalse()
    {
        // values[0] = null(防御性,实际不会发生,chip item 必有值)
        var collection = new ObservableCollection<ModelKind> { ModelKind.Checkpoint };
        var values = new object?[] { null, collection };

        var result = _converter.Convert(values!, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.False((bool)result);
    }

    [Fact]
    public void Convert_NullCollection_ReturnsFalse()
    {
        // values[1] = null(Vm.KindFilters 还没 init 时不应发生,但要 guard)
        var values = new object?[] { ModelKind.Checkpoint, null };

        var result = _converter.Convert(values!, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.False((bool)result);
    }

    [Fact]
    public void Convert_LengthLessThanTwo_ReturnsFalse()
    {
        // MultiBinding 至少 2 个 binding,但要 guard 短值
        var values = new object[] { ModelKind.Checkpoint };

        var result = _converter.Convert(values, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.False((bool)result);
    }

    [Fact]
    public void Convert_CollectionIsNotEnumerable_ReturnsFalse()
    {
        // 防御性:values[1] 不是 IEnumerable → false(string 实现了 IEnumerable<char>,
        // 但 ModelKind 单值不算 IEnumerable — 测试一个不实现 IEnumerable 的实例)
        var notCollection = new object();  // 普通 object,不实现 IEnumerable
        var values = new object[] { ModelKind.Checkpoint, notCollection };

        var result = _converter.Convert(values, typeof(bool), parameter: null, CultureInfo.InvariantCulture);

        Assert.False((bool)result);
    }

    [Fact]
    public void ConvertBack_ThrowsNotSupported()
    {
        // ConvertBack 不支持 — 多选 chip 用 Click handler 改 VM,不走 binding 双向同步。
        Assert.Throws<NotSupportedException>(() =>
            _converter.ConvertBack(value: true, targetTypes: new[] { typeof(bool), typeof(IEnumerable<ModelKind>) },
                parameter: null, CultureInfo.InvariantCulture));
    }
}