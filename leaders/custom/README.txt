# Reshadow 自定义主战者规范（一角色一文件夹 · Agent 友好版）

本目录支持**纯外部热加载**与**一角色一文件夹自包含打包**。
你可以直接把本 README 发给你的 AI Agent（如 Codex / Claude Code / Cursor / Antigravity），让它按规范生成或整理一个角色文件夹放到 `leaders/custom/<角色id>/` 下，重启游戏即可自动生效，无需修改任何代码或拆分文件到其他目录。

---

## 一、标准目录结构（放进 `leaders/custom/<id>/` 即可）

```text
leaders/custom/<id>/               # 文件夹名建议全小写英文/数字/下划线，如 my_hero
├── leader.json                    # [推荐] 角色元信息与头像框缩放参数（缺省时自动按文件夹名生成）
├── <name>.model3.json             # [必填] Live2D Cubism 3/4/5 模型入口文件
├── <name>.moc3                    # [必填] Live2D 骨骼网格二进制
├── <name>.physics3.json           # [推荐] Live2D 物理配置
├── <name>.cdi3.json               # [可选] 参数显示名
├── <name>.4096/ (或 textures/)    # [必填] 模型贴图目录（路径需与 .model3.json 内引用一致）
├── animations/                    # [推荐] 待机等动作 .motion3.json（需在 .model3.json 中注册 Idle）
├── evolve.ogv                     # [可选] 进化全屏演出视频（Theora .ogv，1920x1080，无音轨）
├── wallpaper.ogv                  # [可选] 主界面动态壁纸（Theora .ogv，自动加入主界面随机轮播）
├── wallpaper.png                  # [可选] 主界面壁纸静态底图（加载视频前/回退显示）
├── thumb.png                      # [可选] 选人界面网格缩略图（建议 512x512 透明底 PNG）
└── portrait.png                   # [可选] 选人右侧预览与无进化视频时的静态回退立绘
```

> 参考范例：可直接查看同级 `../live2d/claire/` 等 8 位原创主战目录。

---

## 二、`leader.json` 字段规范

UTF-8 无 BOM JSON 文件：

```json
{
  "id": "my_hero",
  "name": "我的主战",
  "name_en": "MyHero",
  "medallion_zoom": 3.20,
  "medallion_offset_y": 0.28,
  "preview_zoom": 1.05,
  "preview_offset_y": 0.0
}
```

| 字段 | 类型 | 必填 | 说明与调参建议 |
|---|---|---|---|
| `id` | string | 否 | 唯一 ID（小写英文/数字/下划线），缺省取文件夹名 |
| `name` | string | 否 | 游戏内中文显示名，缺省取首字母大写的 `id` |
| `name_en` | string | 否 | 英文名/别名（支持命令行 `--leader0=<id>` 或 `<name_en>` 引用） |
| `medallion_zoom` | float | 否 | 对战主战勋章框内缩放（默认 `2.30`，全身立绘通常需 `2.8 ~ 3.8` 聚焦上半身与脸部） |
| `medallion_offset_y` | float | 否 | 对战勋章框纵向偏移（默认 `0.27`，数值越大画面越往下移、越聚焦头部） |
| `preview_zoom` | float | 否 | 选人界面右侧预览缩放（默认 `1.04`） |
| `preview_offset_y` | float | 否 | 选人界面纵向偏移（默认 `0.0`） |

---

## 三、各素材技术要求与 FFmpeg 转码命令

### 1. Live2D 模型（`.model3.json`）
- 支持标准 **Live2D Cubism 3 / 4 / 5** 导出包（纯 C# 运行时解析，无需额外插件）。
- 若模型包含标准参数（`ParamAngleX/Y/Z`、`ParamBodyAngleX/Y/Z`、`ParamEyeLOpen/ROpen`、`ParamEyeBallX/Y`、`ParamBreath`、`ParamHairFront/Side/Back` 等），引擎会自动驱动待机呼吸与**进化结束后的 Live2D 物理回框动画**。
- 注意：不要把贴图命名为带 `wallpaper` 字样的根目录 `.png`，以免被误识别。

### 2. 进化全屏演出视频（`evolve.ogv`）
- **格式硬要求**：Godot 仅原生播放 **Ogg Theora (`.ogv`)**，**不要直接放 `.mp4`**。
- **推荐规格**：`1920x1080`、`24fps`、无音轨（`-an`）、时长 **`3.5s ~ 5.5s`**（引擎上限截断为 `6.0s`，并自动叠加前 `0.20s` 淡入与末尾 `0.20s` 淡出，播完自动触发 Live2D 回框）。
- **转码命令（MP4 → `evolve.ogv`）**：
  ```bash
  ffmpeg -y -i input_evolve.mp4 -vf "scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=24" -c:v libtheora -q:v 9 -an evolve.ogv
  ```

### 3. 主界面动态壁纸（`wallpaper.ogv` + `wallpaper.png`）
- 只要角色目录下存在 `wallpaper.ogv` 或 `wallpaper.png`，游戏启动时会自动把它纳入主界面 8 秒淡入淡出随机轮播池。
- **构图建议**：`16:9` 宽画幅，**角色主体尽量靠画面右侧**，左侧留出暗色空间给主界面按钮与标题，观感最佳。
- **转码命令（循环 MP4 → `wallpaper.ogv` + 首帧 `wallpaper.png`）**：
  ```bash
  ffmpeg -y -i input_wall.mp4 -vf "scale=1280:720:force_original_aspect_ratio=increase,crop=1280:720,fps=24" -c:v libtheora -q:v 8 -an wallpaper.ogv
  ffmpeg -y -i input_wall.mp4 -frames:v 1 -vf "scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080" wallpaper.png
  ```

### 4. 缩略图与立绘（`thumb.png` / `portrait.png`）
- 查找优先级：`thumb.png`（选人列表优先）→ `portrait.png` → `<id>_clean.png` → `<id>.png`。
- 建议使用透明背景 PNG，人物居中偏上。

---

## 四、给 AI Agent 的快速实机自检命令

在游戏根目录（`Reshadow.exe` 所在目录）执行以下命令，可无需手点直接截屏或录屏验收新主战：

1. **检查对战框缩放与居中（截图）**：
   ```powershell
   .\Reshadow.exe --windowed --resolution 1920x1080 -- --board --leader0=<id> --frames=30 --shot=check_board.png
   ```
2. **检查进化视频播放与 Live2D 回框（录屏 8 秒）**：
   ```powershell
   .\Reshadow.exe --windowed --resolution 1920x1080 --write-movie check_evolve.avi --fixed-fps 30 -- --board --director --leader-native-evolve --leader-shot-clean --leader0=<id> --frames=240 --shot=check_evolve_end.png
   ```
3. **检查主界面壁纸是否正常加载**：
   ```powershell
   .\Reshadow.exe --windowed --resolution 1920x1080 -- --menu --frames=30 --shot=check_menu.png
   ```

> 验收要点：① 勋章框内脸部是否居中（偏小调大 `medallion_zoom`，偏高调大 `medallion_offset_y`）；② `evolve.ogv` 是否为 Theora 编码且无音轨；③ 选人界面缩略图与右侧预览是否清晰无裁切。
