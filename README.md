![CUCharacterLib — Casualties Unknown](docs/assets/banner.png)

# CUCharacterLib

《未知伤亡》（Casualties: Unknown）的自定义角色开发库。角色作者提供角色定义、素材和玩法，库负责选角界面、身份存档、联机同步和读档恢复。

**0.4.4 · API v1 · 实验性**　[English](README_EN.md) · [开发指南与 API](docs/cucharacterlib-api.md) · [更新记录](CHANGELOG.md) · [MPL-2.0](LICENSE)

## 安装

1. 安装 BepInEx 5 和 CUCoreLib。当前适配基线为游戏 1.1.0 和 CUCoreLib 1.2.1。
2. 将 `CUCharacterLib.dll` 和你想玩的角色模组放入 `BepInEx/plugins/`。**库本身不附带可玩角色。**
3. 启动游戏，在选角界面右侧打开角色图鉴，选择角色并确认。

联机时，主机、专服和所有客户端请使用同一批角色库及角色模组 DLL。缺少角色包时，客户端可能只显示模板或占位信息，无法从主机获取完整玩法和素材。

Together 5.5.9、QoL 1.1.9 和 DDEN 均为可选组件。配置文件位于 `BepInEx/config/net.cucharacterlib.cfg`。安装 DDEN 后也可通过 F11 管理器调整。

## 联机重连后身份丢失

进入世界后，在**本人**的 Together 控制台输入以下命令。

```text
cuchar_rebuild
```

> 重新读取存档中的有效身份信息，并重建

命令只恢复当前存档中本人已选择并成功保存的角色。它不接受参数，房主不能代他人执行，专服控制台也不能代执行。没有有效记录时只显示提示。每个身体每 5 秒最多读取一次。

无需开启作弊，命令不会改变当前成就状态。

## 注册第一个角色

在 BepInEx 插件项目中引用 `CUCharacterLib.dll`，在 `Awake` 中注册角色。这个例子使用实验体外观和基础模板，将体力消耗倍率设为 0.8。

```csharp
using BepInEx;
using CUCharacterLib;

[BepInPlugin("example.wanderer", "Wanderer", "1.0.0")]
[BepInDependency("net.cucharacterlib")]
public sealed class WandererPlugin : BaseUnityPlugin
{
    private void Awake()
    {
        CharacterRegistry.Register(new CharacterDefinition
        {
            Id = "example.wanderer:main",
            Template = "experiment",
            Name = new LocalizedText("旅人", "Wanderer"),
            Description = new LocalizedText("擅长远行。", "A tireless walker."),
            Modifiers = new CharacterModifierProfile
            {
                StaminaDrainMultiplier = 0.8f
            }
        });
    }
}
```

编译并安装插件，重新启动游戏，在图鉴中查找“旅人”。发布前请换成自己的插件 GUID 和角色 ID。**发布后保持角色 ID 稳定**，存档和联机都用它识别角色。底层模板可选 `experiment`、`milky`、`dune`，游戏仍使用原生 `charType`。

## 能力与边界

| 需求 | 从这里开始 | 角色模组负责 |
| --- | --- | --- |
| 图鉴、台词、外观、医疗头像 | [角色定义](src/Definitions) 和 [界面](src/UI) | 文案、贴图和解锁条件 |
| 属性成长、技能、增益和减益 | [通用能力](src/Abilities) | 数值、公式、冷却与触发条件 |
| 身体更新、饮食、伤害和恢复 | [身体与玩法](src/Gameplay) | 定义效果与执行间隔，避免逐帧扫描 |
| 初始装备、专属工具和归属检查 | [物品绑定](src/Items) | 用 CUCoreLib 注册真实物品、工具品质和配方 |
| 保存进度、重连与联机操作 | [存档](src/Persistence) 和 [网络](src/Networking) | 设计状态键，在主机校验自定义目标和操作 |

库不提供虚拟合成工具，也不替代游戏的自动存档。完整示例、各端执行时机和兼容性限制见[开发指南](docs/cucharacterlib-api.md)。

## 构建

使用支持 C# 10 的 .NET SDK，目标框架为 `netstandard2.1`。准备好本地游戏、BepInEx 和 CUCoreLib 后，在本仓库根目录执行以下命令，按实际安装位置替换路径。

```powershell
dotnet build CUCharacterLib.csproj -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\Casualties Unknown"
```

产物为 `bin/Release/CUCharacterLib.dll`。项目会在 `BepInEx/plugins/` 和其 `Together/` 子目录查找 CUCoreLib。其他位置可用 `-p:CoreLibDll="完整路径"` 指定。独立构建无需克隆 DDEN。

## 授权

本库源码采用 [Mozilla Public License 2.0](LICENSE)。独立编写、仅调用公开 API 的角色模组可自行选择许可证。分发本库 DLL 时，请告知接收者如何取得该版本对应的 MPL 源码，包括对受许可文件的修改。

横幅与第三方依赖的授权范围见 [NOTICE](NOTICE)。
