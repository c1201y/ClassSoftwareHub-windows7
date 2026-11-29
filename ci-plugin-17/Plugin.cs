using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Extensions.Registry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClassSoftwareHub.CiWidget;

/// <summary>
/// ClassIsland 1.7（WPF）版插件入口：只注册一个「课件续页」组件。
/// 不开窗口、不弹窗、不做悬浮卡 —— 那些都在 CSH 本体里。
/// </summary>
[ClassIsland.Core.Attributes.PluginEntrance]
public class Plugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        services.AddComponent<ResumeComponent>();
    }
}
