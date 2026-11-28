#!/usr/bin/env python3
"""
pack_omega_review.py -- 把 Reshadow-Omega 相关代码打包成一份独立 Markdown，供外部模型一次性审查。

与 tools/pack_repo.py 的区别：
  · 不依赖 git。Omega 的 Python 在仓库外（tools/reshadow_omega/），
    C# 的 tools/decksearch/ 在 game 仓库里是未跟踪目录，git ls-files 看不到它们。
  · 文件清单写死在本脚本里（MANIFEST），顺序即阅读顺序，不随目录变动漂移。
  · 注释不压缩。审查要对照「文档说的」与「代码做的」，注释里的断言本身就是证据。

用法：
  python game/tools/pack_omega_review.py
  python game/tools/pack_omega_review.py --out docs/211-xxx.md
"""

import argparse
import io
import os
import sys

ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..'))

LANG = {
    '.cs': 'csharp', '.py': 'python', '.js': 'javascript', '.json': 'json',
    '.md': 'markdown', '.html': 'html', '.css': 'css', '.sh': 'bash',
    '.csproj': 'xml',
}

# (分册标题, 说明, [路径...])
MANIFEST = [
    ('第 1 册 · Python 训练与推理', 'tools/reshadow_omega/ —— 模型定义、训练循环、CMA-MAE 代理与云端控制', [
        'tools/reshadow_omega/omega_core.py',
        'tools/reshadow_omega/train_omega.py',
        'tools/reshadow_omega/surrogate_cmamae.py',
        'tools/reshadow_omega/colab_ctl.py',
        'tools/reshadow_omega/colab_pro_scale.sh',
    ]),
    ('第 2 册 · C# Omega 核心', 'game/tools/decksearch/Omega/ —— 编码器、推理、Gumbel 搜索、训练管线、生态演化', [
        'game/tools/decksearch/Omega/OmegaEncoder.cs',
        'game/tools/decksearch/Omega/OmegaInference.cs',
        'game/tools/decksearch/Omega/GumbelSearchPilot.cs',
        'game/tools/decksearch/Omega/OmegaTrainingPipeline.cs',
        'game/tools/decksearch/Omega/MetaEcologySolver.cs',
        'game/tools/decksearch/Omega/SynergyDeckGenerator.cs',
        'game/tools/decksearch/Omega/ProgressDocLogger.cs',
    ]),
    ('第 3 册 · 搜索 / 追踪 / 评测工具', 'game/tools/decksearch/ 根目录 —— 公开手牌追踪、符号扫描、残局基准、教师基线、自检与实验台后端', [
        'game/tools/decksearch/PublicHandTracker.cs',
        'game/tools/decksearch/AstCardRoleScanner.cs',
        'game/tools/decksearch/TacticalBenchmarkSuite.cs',
        'game/tools/decksearch/BootstrapBeamTeacher.cs',
        'game/tools/decksearch/Stage1SelfTest.cs',
        'game/tools/decksearch/Stage3SelfTest.cs',
        'game/tools/decksearch/SelfTest.cs',
        'game/tools/decksearch/Dashboard.cs',
        'game/tools/decksearch/DashboardRuns.cs',
        'game/tools/decksearch/Program.cs',
        'game/tools/decksearch/Arena.cs',
        'game/tools/decksearch/Pilot.cs',
        'game/tools/decksearch/Tournament.cs',
        'game/tools/decksearch/DeckFactory.cs',
        'game/tools/decksearch/SearchSettings.cs',
        'game/tools/decksearch/README.md',
        'game/tools/decksearch/DeckSearch.csproj',
    ]),
    ('第 4 册 · Web 实验台前端', 'game/tools/decksearch/wwwroot/', [
        'game/tools/decksearch/wwwroot/index.html',
        'game/tools/decksearch/wwwroot/lab.js',
        'game/tools/decksearch/wwwroot/results.js',
        'game/tools/decksearch/wwwroot/lab.css',
    ]),
    ('第 5 册 · 游戏内核（被 Omega 直接触及的部分）',
     'game/src/KernelV3/ —— 决定化克隆、战争迷雾脱敏、对局推进、VM 求值。'
     '这一册体积最大，只在与搜索正确性相关时才需要逐行读。', [
        'game/src/KernelV3/Battle/BattleState.Clone.cs',
        'game/src/KernelV3/Battle/BattleState.cs',
        'game/src/KernelV3/Battle/PlayerState.cs',
        'game/src/KernelV3/Battle/MatchRunner.cs',
        'game/src/KernelV3/Battle/TurnRunner.cs',
        'game/src/KernelV3/Battle/CombatResolver.cs',
        'game/src/KernelV3/Battle/PreChoiceInspector.cs',
        'game/src/KernelV3/Battle/ChoicePolicy.cs',
        'game/src/KernelV3/Battle/PlayerAction.cs',
        'game/src/KernelV3/Net/FogOfWarSanitizer.cs',
        'game/src/KernelV3/Vm/CardVm.cs',
        'game/src/KernelV3/Vm/CardVm.Nodes.cs',
        'game/src/KernelV3/Vm/VmEval.cs',
        'game/src/KernelV3/Vm/RuntimeEntity.cs',
    ]),
    ('第 6 册 · 数据与配置', '词表、消融报告、卡池配置。体积小，用来核对字段含义', [
        'game/tools/decksearch/models/sv2_01_base_vocab.json',
        'game/tools/decksearch/models/sv2_01_training_ablation.json',
        'game/data/pools/official-standard.pool.json',
        'game/data/pools/official.pool.json',
        'game/data/pools/all-clans.pool.json',
    ]),
    ('第 7 册 · 交接文档（被审查对象的自述）',
     '这一册不是事实来源，是**待核对的断言清单**。逐条问：代码真的这么做吗？'
     '做不到的、只做了一半的、或者靠历史权重才成立的，都算问题。', [
        'docs/210-ReshadowOmega-交接文档.md',
    ]),
]

PREAMBLE = '''## 怎么读这份文档

这是 **Reshadow-Omega** 全栈代码的只读快照，一次给一个审查者看。目标只有一个：
**在开始新一轮模型训练之前，判断现有代码有没有真实缺陷。**

三点阅读须知：

1. **代码是唯一事实来源。** `docs/210-ReshadowOmega-交接文档.md` 里列了大量
   「已修复 / 已通过门禁」的断言。凡是断言与这里的代码对不上，以代码为准，
   并把「文档声称 X，代码实际 Y」当成一条问题记下来。
2. **不要相信门禁数字流传的版本。** 第 6 册的 `sv2_01_training_ablation.json`
   是历史产物，它记录的指标属于**当时**的代码 + **当时**的权重。
   现在的代码改过很多轮，那些数字不能直接为现在的代码背书。
3. **优先级：** 会污染训练数据 / 会泄漏隐藏信息 / 会让搜索与真实规则不一致的缺陷，
   比风格问题和性能问题重要得多。第 1、2、5 册是重灾区。

每一条问题请给出：`文件:行号` + 复现条件 + 为什么是真问题（而非设计选择）。
如果某个可疑点其实是合理的，也请明确说「不是问题」，不要为了凑数而报。
'''

TREE_NOTE = {
    '第 1 册 · Python 训练与推理': '训练侧定义、目标函数、代理模型。审查重点：标签从哪来、切分有没有泄漏、导出权重与 C# 侧是否逐字段对应。',
    '第 2 册 · C# Omega 核心': '审查重点：编码器给出的特征是否全部为公开信息；推理器与 Python 的数值/形状契约；搜索预算、Gumbel 噪声、v_mix、克隆时机。',
    '第 3 册 · 搜索 / 追踪 / 评测工具': '审查重点：公开手牌追踪有没有偷看隐藏区；残局基准是否真的测到宣称的东西；自检断言是否只是走过场。',
    '第 4 册 · Web 实验台前端': '审查重点：前端展示的指标与后端写入的字段是否同名同义；历史报告兼容路径有没有算错。',
    '第 5 册 · 游戏内核（被 Omega 直接触及的部分）': '审查重点：CloneDeterminized 是否做到「隐藏信息不泄漏 + 公开状态完全保真」这对矛盾的双方。这是全系统最危险的一处。',
    '第 6 册 · 数据与配置': '审查重点：词表键与模型 embedding 行是否一一对应；卡池配置是否还挂着测试用假卡包。',
}


def fmt_size(n):
    for unit in ('B', 'KB', 'MB'):
        if n < 1024:
            return ('%d B' % n) if unit == 'B' else ('%.1f %s' % (n, unit))
        n /= 1024.0
    return '%.1f GB' % n


def git_head(path):
    import subprocess
    try:
        r = subprocess.run(['git', '-C', path, 'log', '-1', '--format=%h %s'],
                           capture_output=True, text=True, encoding='utf-8', errors='replace')
        return r.stdout.strip() if r.returncode == 0 else '（无 git 信息）'
    except Exception:
        return '（无 git 信息）'


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--out', default=os.path.join(ROOT, 'docs', '211-ReshadowOmega-全代码审查包.md'))
    ap.add_argument('--max-bytes', type=int, default=2000000)
    ap.add_argument('--split', metavar='DIR',
                    help='额外按分册拆成多个文件写到 DIR（审查者上下文装不下整份时用）')
    args = ap.parse_args()

    # 收集与校验
    sections, missing = [], []
    for title, note, paths in MANIFEST:
        items = []
        for rel in paths:
            full = os.path.join(ROOT, rel.replace('/', os.sep))
            if not os.path.isfile(full):
                missing.append(rel)
                continue
            items.append((rel, os.path.getsize(full)))
        sections.append((title, note, items))

    if missing:
        sys.exit('错误：以下文件不存在 ->\n  ' + '\n  '.join(missing))

    total_files = sum(len(s[2]) for s in sections)
    total_bytes = sum(sz for s in sections for _, sz in s[2])

    out = io.StringIO()
    out.write('# 211 · Reshadow-Omega 全代码审查包\n\n')
    out.write('> 游戏仓库提交：`%s`\n' % git_head(os.path.join(ROOT, 'game')))
    out.write('> 分册：%d　文件：%d　原始体积：%s（代码已完整保留，含注释）\n'
              % (len(sections), total_files, fmt_size(total_bytes)))
    out.write('> 用途：交给一个模型**一次性静态审查**，列出问题，不修改任何文件。\n\n')
    out.write(PREAMBLE + '\n')
    out.write('---\n\n')

    # 分册索引
    out.write('## 分册索引\n\n')
    out.write('| 分册 | 文件数 | 体积 | 内容与审查重点 |\n|---|---|---|---|\n')
    for title, note, items in sections:
        out.write('| %s | %d | %s | %s |\n'
                  % (title, len(items), fmt_size(sum(s for _, s in items)), TREE_NOTE.get(title, '')))
    out.write('| **合计** | **%d** | **%s** | |\n\n' % (total_files, fmt_size(total_bytes)))

    # 文件树
    out.write('## 文件树\n\n```\n')
    for title, _note, items in sections:
        out.write(title + '\n')
        for rel, sz in items:
            out.write('  ' + rel + '  (' + fmt_size(sz) + ')\n')
    out.write('```\n\n')

    # 正文
    out.write('---\n\n')
    for title, note, items in sections:
        out.write('# ' + title + '\n\n')
        out.write('> ' + note + '\n\n')
        for rel, sz in items:
            full = os.path.join(ROOT, rel.replace('/', os.sep))
            body = io.open(full, encoding='utf-8', errors='replace').read()
            if body.startswith('\ufeff'):
                body = body[1:]
            body = body.replace('\r\n', '\n')
            if body.endswith('\n'):
                body = body[:-1]
            ext = os.path.splitext(rel)[1].lower()
            lang = LANG.get(ext, 'text')
            out.write('## `' + rel + '`\n\n')
            out.write('<sub>' + fmt_size(sz) + '</sub>\n\n')
            # 代码块用四个反引号：正文里自带的 ``` 不会提前闭合
            out.write('````' + lang + '\n' + body + '\n````\n\n')

    text = out.getvalue()
    with io.open(args.out, 'w', encoding='utf-8', newline='\n') as f:
        f.write(text)

    if args.split:
        os.makedirs(args.split, exist_ok=True)
        for idx, (title, note, items) in enumerate(sections, 1):
            buf = io.StringIO()
            buf.write('# ' + title + '\n\n')
            buf.write('> ' + note + '\n\n')
            buf.write('> 摘自 `211-ReshadowOmega-全代码审查包.md` 第 %d 册 / 共 %d 册。\n\n'
                      % (idx, len(sections)))
            for rel, sz in items:
                full = os.path.join(ROOT, rel.replace('/', os.sep))
                body = io.open(full, encoding='utf-8', errors='replace').read()
                if body.startswith('\ufeff'):
                    body = body[1:]
                body = body.replace('\r\n', '\n')
                if body.endswith('\n'):
                    body = body[:-1]
                lang = LANG.get(os.path.splitext(rel)[1].lower(), 'text')
                buf.write('## `' + rel + '`\n\n')
                buf.write('````' + lang + '\n' + body + '\n````\n\n')
            short = title.split('·', 1)[1].strip()
            short = ''.join(('-' if c in ' /\\:*?"<>|' else c) for c in short).strip('-')
            name = '211-%d-%s.md' % (idx, short)
            with io.open(os.path.join(args.split, name), 'w', encoding='utf-8', newline='\n') as f:
                f.write(buf.getvalue())
            print('  分册   ' + name)

    nbytes = len(text.encode('utf-8'))
    print('输出：' + os.path.relpath(args.out, ROOT))
    print('  分册   %d' % len(sections))
    print('  文件   %d' % total_files)
    print('  原文   %s' % fmt_size(total_bytes))
    print('  成品   %s' % fmt_size(nbytes))
    print('  约     %s tokens（按 3.2 字节/token 估）' % format(int(nbytes / 3.2), ','))
    if nbytes > args.max_bytes:
        print('  警告   超过 %s' % fmt_size(args.max_bytes))


if __name__ == '__main__':
    main()
