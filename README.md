# Reshadow

基于 **Godot 4.7.2 + C# (.NET 9)** 构建的 *Shadowverse: Worlds Beyond* 粉丝引擎与完整桌面客户端，集**无硬编码 AST 规则内核**、**四端 DIY 造卡工坊**、**神经网络 AI 对战 / 导演模式 / 局域网联机 / 对局回放**与**外置热加载 Live2D / Spine 主战者系统**于一体。

---

## 核心特性

### 1. 纯数据驱动规则内核（`src/KernelV3/`）
- **零卡号硬编码**：所有卡牌由纯数据 `CardDef` + 正交 AST 表达，19 个 `EffectNode` 子类与 29 个 `CoreEvent` 覆盖全部规则结算。
- **英/中双向编译与渲染**：同一份 AST 可同时编译与反编译为英文与简体中文卡面文本。
- **DIY 四端统一**：脚本 / 积木 / 表单 / 中文自然语言四种造卡方式产出同一份 AST，支持自定义兵种、关键词、计数器与 36 项 `MatchRules` 规则覆写。
- **多卡池与构筑校验**：外置热加载卡池（如 `data/二代/`），支持牌组构筑、图鉴检索、原画/异画切换与实时构筑校验。

### 2. 完整对局与演出客户端（`src/Ui/`）
- **四大对局模式**：本地人机对战（内置规则 AI + V10 神经网络 AI）、**导演模式**（双边手操 / 上帝视角明牌 / 牌库调序 / 无限撤销）、**对局回放与接管**、**局域网联机（LAN）**（权威房主防作弊脱敏同步 + 双方共有主战校验）。
- **高清渲染管线**：主战者战斗拱框 `690×500` 2× 超采样 + `4× MSAA` + 7 顶点尖顶内拱精确 SDF 裁剪；Live2D/Spine 贴图支持最高 4K；全局各向异性过滤（`LinearWithMipmapsAnisotropic`）；`256×256 Lanczos` 圆形纹章与 3× 超采样棋子光栅化。
- **全职业自由主战者（热加载，零打包进 `.exe`）**：
  - **Live2D Cubism 5 Core**：原生 C# 驱动 `Live2DCubismCore.dll`，支持 60Hz 物理链与外置 `.ogv` 首尾帧无缝进化视频。
  - **二代 Spine 4.2（`.skel`）**：原生纯 C# `spine-csharp 4.2` 运行时，零原生 DLL 依赖，完整解析 `leader_params_all.json` 逐角色参数（`SpineDisplayParam` / `EvolveStagingParam` / `EvolveVfxVariableSettings` / `LeaderSkinBgController`），1:1 复刻原版三管线进化演出（我方高阶 `_bg` 径向辉光展开 + 两段式推拉运镜、敌方拱框原位播放、仅手动进化触发主战演出、随从棋子图层严格位于主战进化层之上）。
  - **一代 Spine 3.8.97（JSON）**：纯 C# 内存级 3.8 → 4.2 升级器 + `_A.png` 独立 Alpha 通道合成 + 非 PMA 直通渲染，全量兼容一代主战者与简体中文译名表。
  - **零卡顿选人弹窗**：支持离线批量生成静态预览图（`--gen-leader-thumbs`），选人界面仅加载静态 PNG 预览图与分类筛选（`全部 / Live2D / 二代 Spine / 一代 Spine`）+ `↻ 热重载`，进入对局后再加载实时动态模型。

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
│       ├── Spine/                    # 纯 C# Spine 4.2 运行时、3.8 升级器与全量参数目录
│       ├── Decks/                    # 主菜单、牌组构筑、卡牌图鉴与回放中心
│       ├── Diy/                      # DIY 造卡工坊与特效配置弹窗
│       ├── Bridge/                   # 对局控制器与 AI / 联机桥接
│       └── Net/                      # 局域网房间界面与客机客户端
└── leaders/                          # 外置热加载主战者目录结构（运行期与 exe 同级）
```

---

## 外置热加载目录规范（运行期位于 `<exe>/` 同级）

所有卡池与主战者资源均在游戏外置目录热加载，支持在选人界面点击 **`↻ 热重载`** 即时生效：

```text
<Reshadow.exe 所在目录>/
├── data/
│   ├── ai/                           # 神经网络 AI 权重
│   └── 二代/                         # 卡池定义（*.pool.json）与卡包资源
├── decks/                            # 玩家本地牌组与主战偏好
└── leaders/
    ├── live2d/<id>/                  # Live2D 模型（.moc3/.model3.json/.physics3.json/leader.json）
    ├── portraits/                    # 静态立绘（*_clean.png + manifest.json）
    ├── videos/<id>_evolve.ogv        # Live2D/立绘主战的 Theora 进化视频
    ├── thumbs/<safe_id>.png          # 选人界面静态预览图（可由 --gen-leader-thumbs 生成）
    ├── spine/                        # 二代 Spine 4.2（.skel/.atlas/.png + leader_params_all.json + names_zh.json）
    └── spine_gen1/                   # 一代 Spine 3.8（<id>/.prefab/.atlas/.png/_A.png + class_chara_master.csv + names_zh.json）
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

# 3. 为当前所有热加载主战者批量生成/刷新选人界面静态预览图
.\build\Reshadow.exe -- --gen-leader-thumbs
```
