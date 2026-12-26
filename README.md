# Reshadow

> ## 独立性与版权声明 / Non-Affiliation & Disclaimer
>
> **Reshadow** 是一款独立的、非商业、开源**通用集换式卡牌游戏（CCG）规则引擎与桌面客户端**，仅用于游戏架构学习、DIY 卡牌规则实验与人工智能算法研究。
>
> - **无任何官方关联**：本项目与 Cygames, Inc. 及任何第三方游戏厂商、发行商无任何隶属、授权、赞助、背书或合作关系；所有提及的第三方商标与著作权均归其各自权利人所有。
> - **本体不含第三方游戏内容**：本仓库本体仅提供通用的 AST 规则虚拟机、UI 渲染框架、外置资源热加载接口及少量原创示例，**不包含也不分发**任何第三方游戏的卡牌数据、美术素材、音频、模型或其他受版权保护资产。
> - **社区自发扩展与热加载**：所有适配第三方规则或角色的卡池数据包、主战者模型及衍生扩展，均属于社区爱好者的自发创作与本地个人行为，并非本项目本体内容，由使用者自行在本地通过外置目录热加载并自行承担合规责任。
> - **权利人联系**：如任何权利人认为本仓库中的文档、代码或示例存在侵权疑虑，请通过 GitHub Issue 或邮件联系，我们将在核实后第一时间处理或移除。
>
> ---
> *Reshadow is an independent, non-commercial, open-source generic CCG rule engine and desktop client. It is **not affiliated with, endorsed by, sponsored by, or connected to** Cygames, Inc. or any third-party game publisher. The core repository provides only the engine, UI framework, original demo assets, and generic external hot-loading interfaces; any third-party card pools, character models, or custom packs are community-created external content loaded locally by users and are not part of this project.*

---

基于 **Godot 4.7.2 + C# (.NET 9)** 构建的通用集换式卡牌游戏（CCG）规则引擎与完整桌面客户端，集**无硬编码 AST 规则内核**、**四端 DIY 造卡工坊**、**神经网络 AI 对战 / 导演模式 / 局域网联机 / 对局回放**与**外置热加载 Live2D / Spine 主战者扩展接口**于一体。

---

## 核心特性

### 1. 纯数据驱动规则内核（`src/KernelV3/`）
- **零卡号硬编码**：所有卡牌由纯数据 `CardDef` + 正交 AST 表达，19 个 `EffectNode` 子类与 29 个 `CoreEvent` 覆盖全部规则结算。
- **英/中双向编译与渲染**：同一份 AST 可同时编译与反编译为英文与简体中文卡面文本。
- **DIY 四端统一**：脚本 / 积木 / 表单 / 中文自然语言四种造卡方式产出同一份 AST，支持自定义兵种、关键词、计数器与 36 项 `MatchRules` 规则覆写。
- **多卡池热加载与构筑校验**：支持从外置目录热加载任意自定义卡池，提供牌组构筑、图鉴检索、原画/异画切换与实时构筑校验。

### 2. 完整对局与演出客户端（`src/Ui/`）
- **四大对局模式**：本地人机对战（内置规则 AI + V10 神经网络 AI）、**导演模式**（双边手操 / 上帝视角明牌 / 牌库调序 / 无限撤销）、**对局回放与接管**、**局域网联机（LAN）**（权威房主防作弊脱敏同步 + 双方共有主战校验）。
- **高清渲染管线**：主战者战斗拱框 `690×500` 2× 超采样 + `4× MSAA` + 7 顶点尖顶内拱精确 SDF 裁剪；Live2D/Spine 贴图支持最高 4K；全局各向异性过滤（`LinearWithMipmapsAnisotropic`）；`256×256 Lanczos` 圆形纹章与 3× 超采样棋子光栅化。
- **通用外置热加载主战者接口（零打包进 `.exe`）**：
  - **Live2D Cubism 5 Core**：原生 C# 驱动 `Live2DCubismCore.dll`，支持 60Hz 物理链与外置 `.ogv` 进化演出视频（仓库内附原创示例角色）。
  - **Spine 4.2（`.skel`）通用扩展运行时**：原生纯 C# `spine-csharp 4.2` 渲染与外置参数热加载，支持伴生背景层、两段式运镜与手动进化触发规则。
  - **Spine 3.8.97（JSON）兼容升级器**：纯 C# 内存级 3.8 → 4.2 升级器 + 独立 Alpha 通道贴图（`_A.png`）合成与非 PMA 渲染。
  - **零卡顿选人弹窗**：支持离线批量生成静态预览图（`--gen-leader-thumbs`），选人界面仅加载静态 PNG 预览图、支持分类筛选与 `↻ 热重载`，进入对局后再加载实时动态模型。

---

## 目录与模块地图

```text
game/
├── project.godot                     # Godot 4.7 项目配置（GL Compatibility + HiDPI）
├── ShadowverseFan.csproj             # .NET 9 C# 工程
├── src/
│   ├── KernelV3/
│   │   ├── Core/                     # 物理法则、GameSchema、36 项 MatchRules
│   │   ├── Ast/                      # 19 个正交 EffectNode 与 BoolExpr/NumExpr 树
│   │   ├── Vm/                       # 帧栈式卡牌虚拟机与回归测试套件
│   │   ├── Lang/                     # 英/中双向词法、语法编译与卡面渲染
│   │   ├── Battle/                   # 对局状态机、战斗结算与回放录制
│   │   ├── Net/                      # LAN 权威同步协议与战争迷雾脱敏
│   │   ├── Diy/                      # DIY 四端编解码
│   │   └── Packs/                    # 卡包、卡池加载与构筑校验
│   └── Ui/
│       ├── Battle/                   # 战场、拱形主战框、进化演出层、棋子与全屏特效
│       ├── Live2D/                   # Cubism 5 Core 封装、主战注册表、选人弹窗与缩略图生成
│       ├── Spine/                    # 纯 C# Spine 4.2 运行时、3.8 升级器与外置参数目录
│       ├── Decks/                    # 主菜单、牌组构筑、卡牌图鉴与回放中心
│       ├── Diy/                      # DIY 造卡工坊与特效配置弹窗
│       ├── Bridge/                   # 对局控制器与 AI / 联机桥接
│       └── Net/                      # 局域网房间界面与客机客户端
└── leaders/                          # 外置热加载主战者目录结构（运行期与 exe 同级）
```

---

## 外置热加载目录规范（运行期位于 `<exe>/` 同级）

所有卡池与自定义主战者扩展包均由用户在本地放入外置目录热加载，支持在选人界面点击 **`↻ 热重载`** 即时生效：

```text
<Reshadow.exe 所在目录>/
├── data/
│   ├── ai/                           # 神经网络 AI 权重
│   └── <自定义卡池名>/               # 外置卡池定义（*.pool.json）与卡包资源
├── decks/                            # 玩家本地牌组与主战偏好
└── leaders/
    ├── live2d/<id>/                  # Live2D 模型（.moc3/.model3.json/.physics3.json/leader.json）
    ├── portraits/                    # 静态立绘（*.png + manifest.json）
    ├── videos/<id>_evolve.ogv        # Live2D/立绘主战的 Theora 进化视频
    ├── thumbs/<safe_id>.png          # 选人界面静态预览图（可由 --gen-leader-thumbs 生成）
    ├── spine/                        # 外置 Spine 4.2 扩展包（.skel/.atlas/.png + 可选参数与译名表）
    └── spine_gen1/                   # 外置 Spine 3.8 扩展包（<id>/.prefab/.atlas/.png/_A.png + 可选译名表）
```

---

## 构建、发布与常用命令

> 环境要求：Godot 4.7.2 (.NET) 与 .NET 9 SDK（Windows x64）。

```powershell
# 1. 自包含发布 C# 程序集到 build 目录（必须带 --self-contained true）
dotnet publish ShadowverseFan.csproj -c ExportRelease -r win-x64 --self-contained true `
  -o build\data_ShadowverseFan_windows_x86_64

# 2. 实机启动冒烟测试（跑 120 帧自动退出，检查零报错）
.\build\Reshadow.exe --verbose --quit-after 120

# 3. 为当前所有外置热加载主战者批量生成/刷新选人界面静态预览图
.\build\Reshadow.exe -- --gen-leader-thumbs
```
