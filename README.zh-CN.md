# AstralDivide

[English](README.md) | **简体中文**

AstralDivide 的源代码。这是一个 [SPT](https://sp-mod.com/) 5.0 的模组：两位独立商人，和主线交叉进行的剧情，十八套来自《少女前线 2》的二次元服装，以及配套的专属武器和语音。

![AstralDivide](res/ShowCase.png)

> **1.0.0 是测试版**，数值和细节还可能调整。SPT 4.1.x 请用 [0.3.0](https://github.com/TricolourSky/AstralDivide/releases/tag/V0.3.0)。

## 仓库里有什么

| 路径 | 是什么 | 编出来的文件 |
|---|---|---|
| `src/` | SPT 服务端模组（.NET 10）：登记商人、货架、服装和头部、专属武器、自定义 BOSS | `AstralDivide.dll` |
| `client/` | BepInEx 6 客户端插件（.NET 10）：让服装能穿、头发和衣服的物理、角色的渲染、表情、缩略图、服务页、自定义 BOSS | `AstralDivide.Client.dll` |
| `LICENSE`、`NOTICE.txt` | 许可文本 | |

发布包里的两个 DLL 就是用这份代码编译的。

**仓库里没有的**：模型包、语音、缩略图、表情和动作、物理参数、商人和武器数据、剧情内容包。它们不是代码，随发布包一起发。用这个仓库编译，只会得到两个 DLL。

## 安装

玩家不需要自己编译：

1. 装好 SPT 5.0.0 和 [VisitAPI 1.4.1](https://github.com/TricolourSky/VisitAPI/releases)。
2. 关掉游戏和 SPT 服务端。
3. 从[发布页](https://github.com/TricolourSky/AstralDivide/releases)更新说明里的链接下载压缩包，解压到 SPT 根目录，就是有 `BepInEx` 和 `SPT_Runtime` 的那一层。

## 从源码编译

需要：

- .NET 10 SDK。
- 一份装好的 SPT 5.0.0，并且至少开到过一次主菜单。客户端工程引用的是游戏和 BepInEx 的程序集，其中 `BepInEx\interop` 是第一次开游戏时生成的。仓库里不含任何游戏文件。

服务端工程按官方 NuGet 包 `SPTushonka.*` 5.0.0 编译，不需要装游戏。

下面的 `<SPT>` 指你的 SPT 根目录：

```
dotnet build src\AstralDivide.csproj -c Release
dotnet build client\AstralDivide.Client.csproj -c Release -p:GameDir=<SPT>
```

编出来的 DLL 在各自的 `bin\Release\` 下面，默认不会动你的 SPT。加上 `-p:Deploy=true` 会直接拷进 SPT（服务端工程还要写 `-p:SptDir=<SPT>\SPT_Runtime`），拷之前先关掉游戏和服务端。

## 许可

- **代码**：GNU 通用公共许可证第 3 版（GPL-3.0），见 [LICENSE](LICENSE)。
- **作者自己制作的图片和剧情**：© TricolourSky，CC BY-NC-ND 4.0。
- **角色和武器的模型、贴图、语音、表情、部分动作和服装缩略图**：出自《少女前线 2：追放》，权利归散爆网络所有，不适用上面的许可。

细节见 [NOTICE.txt](NOTICE.txt)。

AstralDivide 是非商业的同人作品，与散爆网络、Battlestate Games、SPT 团队均无关联。
