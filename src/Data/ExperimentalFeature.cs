using System;
using System.Collections.Generic;

namespace ClassSoftwareHub.Desktop.Data;

/// <summary>
/// 一条「实验性功能」的定义（实验性功能总览页用）。
///
/// 为什么是 <see cref="Tag"/> 而不是 <c>Type Page</c>（对比 <see cref="ToolDef"/>）：
///    实验性功能挂在左侧导航的「实验性功能」分组下，点卡片必须走
///    <c>ShellPage.NavigateTo(tag)</c> 才能把左侧高亮一起带走；直接 <c>Frame.Navigate</c> 会跳页但高亮留在原地。
/// </summary>
public sealed class ExperimentalFeature
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";

    /// <summary>一句话说明（卡片第二行，别写长）。</summary>
    public string Desc { get; init; } = "";

    /// <summary>SEGOEICONS 字形码。</summary>
    public string Glyph { get; init; } = "";

    /// <summary>导航 tag（<c>ShellPage.NavigateTagCore</c> 里要有对应的 case）。</summary>
    public string Tag { get; init; } = "";

    /// <summary>无障碍 / 调试用。</summary>
    public override string ToString() => Name;
}

/// <summary>
/// 「实验性功能」这一组的结算清单 —— 页面标题旁那枚「实验性功能」标记靠它判定显示与否。
///
/// <para>
/// 上游 1.10 把这份清单从 <c>ExperimentalPage</c> 里提到 <c>Data/ExperimentalFeatureCatalog.cs</c>，
/// 让「导航子项 / 总览页卡片 / 页面标题旁的标记」三处同源。本移植版把清单放在本文件
/// （文件名不同：目标是 <c>Data/ExperimentalFeature.cs</c>，见移植任务说明）。
/// </para>
///
/// <para>
/// ⚠️ 本移植版的「实验性功能」导航子项仍然是 <c>ShellPage.axaml</c> 里 XAML 硬写的
/// （FA 2.4.1 的选中竖线只认 XAML 子项，原因见那里的长注释），所以加一项要改三处：
/// ① 这里；② <c>ShellPage.axaml</c> 的子项；③ <c>NavigateTagCore</c> 的 case。
/// 本移植版还有一条差异：清单为空时 <c>ShellPage</c> 会把 <c>ExperimentalNav</c> 整块收起
/// （<c>ShellPage.axaml.cs</c> 的 <c>ConfigureExperimentalNav</c>），清单非空时自动恢复显示。
/// </para>
///
/// <para>
/// ⛔ 判断标准：**成熟度不够**才放这儿，不是"系统类"就放这儿。
/// 系统工具（磁盘、关机、校验、取色）在 <see cref="ToolCatalog"/> 的 <c>System</c> 组里，
/// 那一组已经是正式功能 —— 两边不要互相搬来搬去（转正时就该从这张表删掉）。
/// </para>
/// </summary>
public static class ExperimentalFeatureCatalog
{
    /// <summary>
    /// 清单。顺序与 <c>ExperimentalPage</c> 的卡片一致（新的追加在对应位置）。
    /// <para>
    /// ⛔ **目前为空**（上游 1.2.5）：唯一一项「程序专杀」验收通过后已转正，
    /// 从本表移除并并入系统工具（见 <see cref="ToolCatalog"/> 的 <c>procguard</c> 条目）。
    /// 空表时导航里的「实验性功能」分组会整块收起（见 <c>ShellPage</c> 构造里的 ExperimentalNav 处理）；
    /// 以后再加实验特性，往这里加一条即可自动恢复。
    /// </para>
    /// <para>
    /// ⚠️ 本移植版独有项不在这里：虚拟键盘已提升为独立导航项（Win7 保留功能，上游已下线）；
    /// 自动关机已随上游转正进 <see cref="ToolCatalog"/> 的 System 组。
    /// 本机核实 / 应用卸载 / 开机启动项 按上游从导航与搜索入口撤下，**路由 case 保留**（深链仍可进）。
    /// </para>
    /// </summary>
    public static readonly IReadOnlyList<ExperimentalFeature> All = new List<ExperimentalFeature>
    {
        // 「程序专杀」（procguard）已转正，不再是实验性功能（见 ToolCatalog）。
    };

    /// <summary>
    /// 按导航 tag 找一条定义；找不到返回 null。
    ///
    /// <para>
    /// 页面标题旁那枚「实验性功能」标记（<c>Controls/ExperimentalBadge</c>）就靠它决定显示与否：
    /// **功能转正时只要从这里删掉这一条，标志会自动消失**，不用回头去改页面
    /// （2026-11-03 Nick 定的规矩，见 MustRead）。
    /// </para>
    /// </summary>
    public static ExperimentalFeature? Find(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;

        foreach (var def in All)
        {
            if (string.Equals(def.Tag, tag, StringComparison.OrdinalIgnoreCase)) return def;
        }

        return null;
    }
}
