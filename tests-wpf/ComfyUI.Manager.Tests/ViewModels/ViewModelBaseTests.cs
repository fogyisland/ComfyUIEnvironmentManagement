using System.Collections.Generic;
using System.ComponentModel;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// <see cref="ViewModelBase"/> —— 所有 ViewModel 的 <c>INotifyPropertyChanged</c> 基类。
///
/// <para>盘点(2026-12-03)显示这个基类此前<b>零测试引用</b>,而全项目 70+ 个 ViewModel
/// 的属性刷新都建立在它的两个方法上:<c>SetField</c> 判等短路 + <c>RaisePropertyChanged</c>
/// 广播。基类写错不会抛异常,只会让界面「不刷新」—— 这类缺陷只有跑起来才看得见。</para>
/// </summary>
public class ViewModelBaseTests
{
    private sealed class Probe : ViewModelBase
    {
        private string _name = "initial";
        private int _count;

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }

        public int Count
        {
            get => _count;
            set => SetField(ref _count, value);
        }

        /// <summary>暴露 SetField 的返回值,用于断言「同值不触发」。</summary>
        public bool SetName(string value) => SetField(ref _name, value);

        public void Touch() => RaisePropertyChanged();

        public void TouchNamed(string propertyName) => RaisePropertyChanged(propertyName);
    }

    [Fact]
    public void SetField_NewValue_RaisesOnceWithCallerName()
    {
        var vm = new Probe();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Name = "changed";

        Assert.Equal("changed", vm.Name);
        Assert.Equal(new[] { nameof(Probe.Name) }, raised);
    }

    [Fact]
    public void SetField_SameValue_DoesNotRaise()
    {
        var vm = new Probe();
        var raised = 0;
        vm.PropertyChanged += (_, _) => raised++;

        vm.Name = "initial";     // 与默认值相同
        Assert.False(vm.SetName("initial"));
        Assert.Equal(0, raised);
        Assert.Equal("initial", vm.Name);
    }

    [Fact]
    public void SetField_DifferentValue_ReturnsTrueAndRaises()
    {
        var vm = new Probe();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.True(vm.SetName("other"));
        // 🔴 [CallerMemberName] 取的是**调用 SetField 的那个成员**,不是字段所属的属性:
        // 从辅助方法 SetName 里调,事件名就是 "SetName"。属性 setter 里直接调才会拿到属性名
        // (见 SetField_NewValue_RaisesOnceWithCallerName)。这条语义必须钉住 ——
        // 有人为了「复用」把 setter 里的 SetField 挪进辅助方法,界面就再也收不到属性名正确的通知。
        Assert.Equal(new[] { nameof(Probe.SetName) }, raised);
        Assert.Equal("other", vm.Name);
    }

    [Fact]
    public void SetField_UsesValueEqualityNotReference()
    {
        var vm = new Probe();
        var raised = 0;
        vm.PropertyChanged += (_, _) => raised++;

        vm.Count = 5;
        vm.Count = 5;            // 值相等 → 不该再触发
        vm.Count = 6;

        Assert.Equal(2, raised);
        Assert.Equal(6, vm.Count);
    }

    [Fact]
    public void RaisePropertyChanged_WithoutName_UsesCallerMemberName()
    {
        var vm = new Probe();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.Touch();

        Assert.Equal(new[] { nameof(Probe.Touch) }, raised);
    }

    [Fact]
    public void RaisePropertyChanged_WithExplicitName_UsesIt()
    {
        var vm = new Probe();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.TouchNamed("IsInstallRunning");

        Assert.Equal(new[] { "IsInstallRunning" }, raised);
    }

    [Fact]
    public void PropertyChanged_SenderIsTheViewModel()
    {
        var vm = new Probe();
        object? sender = null;
        vm.PropertyChanged += (s, _) => sender = s;

        vm.Name = "x";

        Assert.Same(vm, sender);
    }

    [Fact]
    public void NoSubscriber_DoesNotThrow()
    {
        var vm = new Probe();
        vm.Name = "no-listener";     // PropertyChanged 为 null 时不能抛
        vm.Touch();
        Assert.Equal("no-listener", vm.Name);
    }

    [Fact]
    public void ImplementsINotifyPropertyChanged()
    {
        Assert.IsAssignableFrom<INotifyPropertyChanged>(new Probe());
    }
}
