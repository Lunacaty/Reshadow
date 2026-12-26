using System;
using System.Collections.Generic;
using Godot;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.Ui.Battle;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Diy;

/// <summary>
/// Cosmetic draft editor. The preview uses the real renderers inside a private
/// 1280×720 viewport, not a match or a card/ability mutation. The containing
/// workshop is the sole owner of persistence; cancelling never changes it.
/// </summary>
internal partial class DiyVfxDialog : Control
{
    private static readonly Color FrameBg = new("211A27");
    private static readonly Color FrameEdge = new("846647");
    private static readonly Vector2 PreviewRes = new(1280,720);
    private static readonly Vector2 Source = new(355,468);
    private static readonly Vector2 Target = new(920,260);
    private static readonly Vector2 Center = new(640,360);

    private CardDef _def;
    private Action<DiyVfxDraft> _accepted;
    private Editor _attack, _entry;
    private PanelContainer _panel;
    private Label _previewNote, _previewStatus;
    private TextureRect _previewImage;
    private Button _previewAttack, _previewEntry, _stopButton;
    private SubViewport _viewport;
    private BattleVfxDirector _director;
    private FullscreenEntryFxLayer _fullscreen;
    private Control _sourceMarker, _targetMarker, _entryMarker;
    private AttackFxProfile? _playingAttack;
    private EntryFxProfile? _playingEntry;
    private readonly (EntryFxProfile profile, Vector2 center, float progress)[] _localFrame = new (EntryFxProfile, Vector2, float)[1];
    private float _elapsed;
    private bool _uiClosing, _suppressPreviewReset;

    private sealed class Editor
    {
        internal OptionButton Picker;
        internal ColorPickerButton Primary, Secondary;
        internal HSlider Strength;
        internal Label StrengthValue, Hint;
        internal IReadOnlyList<string> Ids;
        internal bool Enabled, StrengthChanged;
        internal AttackFxProfile? InitialAttack;
        internal EntryFxProfile? InitialEntry;
        internal string Id => Enabled && Picker.Selected > 0 && Picker.Selected <= Ids.Count
            ? Ids[Picker.Selected-1] : null;
    }

    internal void Setup(CardDef def,DiyVfxDraft draft,Action<DiyVfxDraft> accepted)
    {
        _def=def ?? throw new ArgumentNullException(nameof(def));
        _accepted=accepted;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter=MouseFilterEnum.Stop;
        ZIndex=100;
        SetProcess(false);

        var dim=new ColorRect { Color=new Color(0,0,0,.72f), MouseFilter=MouseFilterEnum.Stop };
        dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(dim);
        _panel=new PanelContainer { MouseFilter=MouseFilterEnum.Stop, ClipContents=true };
        _panel.AddThemeStyleboxOverride("panel",SvWbTheme.MakePanelBox(FrameBg,FrameEdge,12,2,10));
        AddChild(_panel);
        Resized+=LayoutDialog;
        LayoutDialog();

        var margin=new MarginContainer();
        foreach(var side in new[]{"left","right","top","bottom"})
            margin.AddThemeConstantOverride("margin_"+side,16);
        _panel.AddChild(margin);
        var content=new VBoxContainer();
        content.AddThemeConstantOverride("separation",10);
        margin.AddChild(content);
        var title=Text("视觉特效工坊",21,SvWbTheme.AccentGold);
        content.AddChild(title);
        var subtitle=Text("《"+DisplayName(def)+"》  ·  仅改视觉，不改变任何卡牌能力或规则",12,SvWbTheme.TextSecondary);
        subtitle.AutowrapMode=TextServer.AutowrapMode.WordSmart;
        content.AddChild(subtitle);

        var scroll=new ScrollContainer { SizeFlagsVertical=SizeFlags.ExpandFill, HorizontalScrollMode=ScrollContainer.ScrollMode.Auto };
        content.AddChild(scroll);
        var body=new HBoxContainer { SizeFlagsHorizontal=SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation",12);
        scroll.AddChild(body);

        var left=new VBoxContainer { CustomMinimumSize=new Vector2(346,0), SizeFlagsHorizontal=SizeFlags.ExpandFill };
        left.AddThemeConstantOverride("separation",9);
        body.AddChild(left);
        bool follower=def.Kind==CardKind.Follower, amulet=def.Kind==CardKind.Amulet, spell=def.Kind==CardKind.Spell;
        _attack=BuildEditor(left,"攻击时",follower,
            BattleFxProfiles.AttackTemplates,draft?.Attack,null);
        var entryChoices=new List<string>();
        if(follower||amulet) entryChoices.AddRange(BattleFxProfiles.LocalTemplates);
        if(follower||amulet||spell) entryChoices.AddRange(BattleFxProfiles.FullTemplates);
        _entry=BuildEditor(left,spell?"法术演出":"入场时",follower||amulet||spell,
            entryChoices,null,draft?.Entry);

        var right=new VBoxContainer { CustomMinimumSize=new Vector2(340,0), SizeFlagsHorizontal=SizeFlags.ExpandFill };
        right.AddThemeConstantOverride("separation",8);
        body.AddChild(right);
        right.AddChild(Text("即时预览",15,SvWbTheme.AccentGold));
        _previewNote=Text("真实特效渲染器 · 16:9 独立预览 · 不启动对局",11,SvWbTheme.TextSecondary);
        _previewNote.AutowrapMode=TextServer.AutowrapMode.WordSmart;
        right.AddChild(_previewNote);
        var screen=new PanelContainer { CustomMinimumSize=new Vector2(0,196), SizeFlagsHorizontal=SizeFlags.ExpandFill };
        screen.AddThemeStyleboxOverride("panel",SvWbTheme.MakePanelBox(new Color("0F1423"),FrameEdge,5,1,0));
        right.AddChild(screen);
        _previewImage=new TextureRect
        {
            ExpandMode=TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode=TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize=new Vector2(0,192),
            MouseFilter=MouseFilterEnum.Ignore
        };
        screen.AddChild(_previewImage);
        _previewStatus=Text("选择模板，然后点击播放。两类特效独立保存。",12,SvWbTheme.TextSecondary);
        _previewStatus.AutowrapMode=TextServer.AutowrapMode.WordSmart;
        right.AddChild(_previewStatus);
        var play=new HBoxContainer();
        play.AddThemeConstantOverride("separation",6);
        right.AddChild(play);
        _previewAttack=MakeButton("播放攻击",()=>StartPreview(true)); play.AddChild(_previewAttack);
        _previewEntry=MakeButton(spell?"播放法术":"播放入场",()=>StartPreview(false)); play.AddChild(_previewEntry);
        _stopButton=MakeButton("停止",()=>StopPreview(true)); play.AddChild(_stopButton);
        _stopButton.Disabled=true;
        right.AddChild(Text("自动：沿用卡名、稀有度等默认规则；视频使用原始画面，颜色与强度仅影响程序特效及视频回退。",11,SvWbTheme.TextMuted));

        var footer=new HBoxContainer { Alignment=BoxContainer.AlignmentMode.End };
        footer.AddThemeConstantOverride("separation",8);
        content.AddChild(footer);
        var reset=MakeButton("全部恢复自动",ResetDraft); footer.AddChild(reset);
        var cancel=MakeButton("取消",Close); footer.AddChild(cancel);
        var apply=MakeButton("应用到当前卡",Accept,true); footer.AddChild(apply);
        SetEditorAvailability(_attack);
        SetEditorAvailability(_entry);
        RefreshPreviewButtons();
    }

    // Keep the modal within the existing layout at ordinary desktop sizes.
    // The content scrolls vertically in compact windows instead of hiding buttons.
    private void LayoutDialog()
    {
        if(_panel==null)return;
        var area=Size;
        if(area.X<1||area.Y<1)return;
        var wanted=new Vector2(Mathf.Min(930,Mathf.Max(0,area.X-28)),Mathf.Min(600,Mathf.Max(0,area.Y-26)));
        _panel.Position=(area-wanted)*.5f;
        _panel.Size=wanted;
    }

    private Editor BuildEditor(VBoxContainer host,string title,bool enabled,IReadOnlyList<string> ids,
        AttackFxProfile? initialAttack,EntryFxProfile? initialEntry)
    {
        var ed=new Editor { Ids=ids, Enabled=enabled, InitialAttack=initialAttack, InitialEntry=initialEntry };
        var panel=new PanelContainer();
        panel.AddThemeStyleboxOverride("panel",SvWbTheme.MakePanelBox(new Color("2D2430"),FrameEdge,7,1,0));
        host.AddChild(panel);
        var inset=new MarginContainer();
        foreach(var side in new[]{"left","right","top","bottom"})inset.AddThemeConstantOverride("margin_"+side,10);
        panel.AddChild(inset);
        var rows=new VBoxContainer();
        rows.AddThemeConstantOverride("separation",5);
        inset.AddChild(rows);
        rows.AddChild(Text(title,14,SvWbTheme.AccentGold));
        ed.Picker=new OptionButton { CustomMinimumSize=new Vector2(0,34), FitToLongestItem=false };
        ed.Picker.AddItem("自动（默认分配）");
        for(int i=0;i<ids.Count;i++)
            ed.Picker.AddItem(BattleFxProfiles.DisplayTemplateName(ids[i]));
        SvWbTheme.StyleButton(ed.Picker);
        SvWbTheme.StyleOptionPopup(ed.Picker);
        rows.AddChild(ed.Picker);
        int selected=FindSelection(ids,initialAttack?.Template??initialEntry?.Template);
        ed.Picker.Select(selected);

        Color primary=initialAttack?.Primary??initialEntry?.Primary??new Color("78DFFF");
        Color secondary=initialAttack?.Secondary??initialEntry?.Secondary??new Color("FFE4A7");
        ed.Primary=new ColorPickerButton { Color=primary,EditAlpha=false, CustomMinimumSize=new Vector2(98,28) };
        ed.Secondary=new ColorPickerButton { Color=secondary,EditAlpha=false, CustomMinimumSize=new Vector2(98,28) };
        SvWbTheme.StyleButton(ed.Primary);
        SvWbTheme.StyleButton(ed.Secondary);
        var colors=new HBoxContainer();
        colors.AddThemeConstantOverride("separation",6);
        rows.AddChild(colors);
        colors.AddChild(Text("主色",11,SvWbTheme.TextSecondary));
        colors.AddChild(ed.Primary);
        colors.AddChild(Text("辅色",11,SvWbTheme.TextSecondary));
        colors.AddChild(ed.Secondary);

        var strengthRow=new HBoxContainer();
        strengthRow.AddThemeConstantOverride("separation",8);
        rows.AddChild(strengthRow);
        strengthRow.AddChild(Text("强度",11,SvWbTheme.TextSecondary));
        ed.Strength=new HSlider { MinValue=.35,MaxValue=1.35,Step=.01,Value=initialAttack?.Strength??initialEntry?.Strength??1f,
            SizeFlagsHorizontal=SizeFlags.ExpandFill,CustomMinimumSize=new Vector2(110,24) };
        strengthRow.AddChild(ed.Strength);
        ed.StrengthValue=Text(ed.Strength.Value.ToString("0.00")+"×",11,SvWbTheme.TextSecondary);
        ed.StrengthValue.CustomMinimumSize=new Vector2(46,0);
        strengthRow.AddChild(ed.StrengthValue);
        ed.Hint=Text("",11,SvWbTheme.TextMuted);
        ed.Hint.AutowrapMode=TextServer.AutowrapMode.WordSmart;
        rows.AddChild(ed.Hint);
        ed.Picker.ItemSelected+=_=>EditorChanged(ed);
        ed.Primary.ColorChanged+=_=>MaybeStopPreview();
        ed.Secondary.ColorChanged+=_=>MaybeStopPreview();
        ed.Strength.ValueChanged+=value=>
        {
            ed.StrengthChanged=true;
            ed.StrengthValue.Text=value.ToString("0.00")+"×";
            MaybeStopPreview();
        };
        return ed;
    }

    private void EditorChanged(Editor ed)
    {
        SetEditorAvailability(ed);
        RefreshPreviewButtons();
        MaybeStopPreview();
    }

    private static int FindSelection(IReadOnlyList<string> ids,string id)
    {
        for(int i=0;i<ids.Count;i++)if(ids[i]==id)return i+1;
        return 0;
    }

    private static void SetEditorAvailability(Editor ed)
    {
        if(ed==null)return;
        ed.Picker.Disabled=!ed.Enabled;
        bool custom=ed.Enabled&&ed.Id!=null;
        ed.Primary.Disabled=ed.Secondary.Disabled=!custom;
        ed.Strength.Editable=custom;
        ed.Hint.Text=!ed.Enabled?"此卡种不支持该类演出。":
            !custom?"自动分配；保存后清除该类自定义设置。":
            BattleFxProfiles.IsFullTemplate(ed.Id)?"4 秒原始影片；色彩/强度仅在影片回退时生效。":
            "颜色与强度即时作用于实际程序特效。";
    }

    private static Label Text(string value,int size,Color color)
    {
        var l=new Label { Text=value };
        l.AddThemeFontSizeOverride("font_size",size);
        l.AddThemeColorOverride("font_color",color);
        return l;
    }

    private static Button MakeButton(string text,Action click,bool primary=false)
    {
        var b=new Button{Text=text,CustomMinimumSize=new Vector2(108,32)};
        SvWbTheme.StyleButton(b,isPrimary:primary);
        b.Pressed+=click;
        return b;
    }

    private static string DisplayName(CardDef d)=>string.IsNullOrWhiteSpace(d.NameChs)?d.Name:d.NameChs;
    private static Color Opaque(Color c)=>new(c.R,c.G,c.B,1f);
    private AttackFxProfile? BuildAttack()
    {
        var id=_attack.Id;
        if(id==null)return null;
        var duration=_attack.InitialAttack is {} old&&old.Template==id?old.Duration:.60f;
        float strength=!_attack.StrengthChanged&&_attack.InitialAttack is {} initial&&initial.Template==id
            ? initial.Strength : (float)_attack.Strength.Value;
        return new AttackFxProfile(id,Opaque(_attack.Primary.Color),Opaque(_attack.Secondary.Color),strength,duration);
    }

    private EntryFxProfile? BuildEntry()
    {
        var id=_entry.Id;
        if(id==null)return null;
        bool full=BattleFxProfiles.IsFullTemplate(id);
        float duration=_entry.InitialEntry is {} old&&old.Template==id?old.Duration:BattleFxProfiles.DefaultEntryDuration(id);
        float strength=!_entry.StrengthChanged&&_entry.InitialEntry is {} initial&&initial.Template==id
            ? initial.Strength : (float)_entry.Strength.Value;
        return new EntryFxProfile(id,Opaque(_entry.Primary.Color),Opaque(_entry.Secondary.Color),strength,duration,full);
    }

    private EntryFxProfile? PreviewEntry()=>BuildEntry()??(_def.Kind==CardKind.Spell?BattleFxProfiles.AutomaticSpell(_def):
        _entry.Enabled?BattleFxProfiles.AutomaticEntry(_def):null);
    private void RefreshPreviewButtons()
    {
        if(_previewAttack==null||_previewEntry==null)return;
        _previewAttack.Disabled=!_attack.Enabled;
        _previewEntry.Disabled=!_entry.Enabled||PreviewEntry()==null;
    }
    private void MaybeStopPreview(){if(!_suppressPreviewReset&&IsProcessing())StopPreview(true);}

    private void ResetDraft()
    {
        _suppressPreviewReset=true;
        _attack.Picker.Select(0); _entry.Picker.Select(0);
        foreach(var ed in new[]{_attack,_entry})
        {
            ed.Primary.Color=new Color("78DFFF");ed.Secondary.Color=new Color("FFE4A7");
            ed.Strength.Value=1;SetEditorAvailability(ed);
        }
        _suppressPreviewReset=false;
        StopPreview(false);RefreshPreviewButtons();
        _previewStatus.Text="已恢复自动（尚未保存）。";
    }

    private void EnsurePreview()
    {
        if(_viewport!=null)return;
        _viewport=new SubViewport
        {
            Size=new Vector2I((int)PreviewRes.X,(int)PreviewRes.Y),
            TransparentBg=false,
            RenderTargetUpdateMode=SubViewport.UpdateMode.Once,
            Disable3D=true
        };
        AddChild(_viewport);
        var stage=new Control { Size=PreviewRes, MouseFilter=MouseFilterEnum.Ignore };
        _viewport.AddChild(stage);
        var bg=new ColorRect { Position=Vector2.Zero,Size=PreviewRes,Color=new Color("10192C"), MouseFilter=MouseFilterEnum.Ignore };
        stage.AddChild(bg);
        var halo=new VfxPolishCanvas {
            Paint=canvas=>
            {
                canvas.DrawArc(Center,290f,0,Mathf.Tau,96,new Color(.44f,.5f,.65f,.35f),2f,true);
                canvas.DrawArc(Center,236f,0,Mathf.Tau,96,new Color(.44f,.5f,.65f,.24f),1f,true);
                canvas.DrawLine(new Vector2(84,600),new Vector2(1196,600),new Color(.44f,.5f,.65f,.18f),1f,true);
            }
        };
        stage.AddChild(halo);
        _sourceMarker=AddMarker(stage,Source,"攻击方");
        _targetMarker=AddMarker(stage,Target,"目标");
        _entryMarker=AddMarker(stage,Center,"入场位置");
        _director=new BattleVfxDirector();
        stage.AddChild(_director);
        _fullscreen=new FullscreenEntryFxLayer { ZIndex=90 };
        stage.AddChild(_fullscreen);
        _fullscreen.Hide();
        _previewImage.Texture=_viewport.GetTexture();
    }

    private static Control AddMarker(Control owner,Vector2 center,string text)
    {
        var marker=new PanelContainer { Position=center-new Vector2(70,40),Size=new Vector2(140,80),
            MouseFilter=MouseFilterEnum.Ignore };
        marker.AddThemeStyleboxOverride("panel",SvWbTheme.MakePanelBox(new Color("273650"),new Color("978369"),5,2,2));
        owner.AddChild(marker);
        var label=Text(text,25,new Color("D4CDB8"));
        label.HorizontalAlignment=HorizontalAlignment.Center;
        label.VerticalAlignment=VerticalAlignment.Center;
        label.MouseFilter=MouseFilterEnum.Ignore;
        marker.AddChild(label);
        return marker;
    }

    private void StartPreview(bool attack)
    {
        if(_uiClosing)return;
        if(attack&&!_attack.Enabled)return;
        var entry=attack?null:PreviewEntry();
        if(!attack&&entry==null)return;
        StopPreview(false);EnsurePreview();
        _elapsed=0;
        _viewport.RenderTargetUpdateMode=SubViewport.UpdateMode.Always;
        _playingAttack=attack?BattleFxProfiles.PresentationAttack(BuildAttack()??BattleFxProfiles.AutomaticAttack(_def)):null;
        _playingEntry=entry;
        _sourceMarker.Visible=attack;_targetMarker.Visible=attack;_entryMarker.Visible=!attack;
        if(_playingAttack is {} a)
        {
            _director.DisplayAttack(a,Source,Target,0);
            _previewStatus.Text="播放 · "+BattleFxProfiles.DisplayTemplateName(a.Template);
            GD.Print($"[diy-vfx-preview] start kind=attack template={a.Template}");
        }
        else if(entry is {} e)
        {
            if(e.FullScreen)_fullscreen.Begin(e);
            else
            {
                _localFrame[0]=(e,Center,0);
                _director.DisplayLocalEntries(_localFrame);
            }
            _previewStatus.Text="播放 · "+BattleFxProfiles.DisplayTemplateName(e.Template);
            GD.Print($"[diy-vfx-preview] start kind={(e.FullScreen?"fullscreen":"local")} template={e.Template}");
        }
        _stopButton.Disabled=false;
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        _elapsed+=(float)delta;
        if(_playingAttack is {} a)
        {
            float phase=Mathf.Clamp(_elapsed/Mathf.Max(.01f,a.Duration),0,1);
            _director.DisplayAttack(a,Source,Target,phase);
            if(phase>=1)StopPreview(true);
        }
        else if(_playingEntry is {} e)
        {
            if(e.FullScreen)
            {
                if(!_fullscreen.Running)StopPreview(true);
            }
            else
            {
                float phase=Mathf.Clamp(_elapsed/Mathf.Max(.01f,e.Duration),0,1);
                _localFrame[0]=(e,Center,phase);
                _director.DisplayLocalEntries(_localFrame);
                if(phase>=1)StopPreview(true);
            }
        }
        else StopPreview(false);
    }

    private void StopPreview(bool showStatus)
    {
        if(_director!=null&&GodotObject.IsInstanceValid(_director))_director.ClearProfileEffects();
        if(_fullscreen!=null&&GodotObject.IsInstanceValid(_fullscreen))_fullscreen.ClearFx();
        if(_viewport!=null&&GodotObject.IsInstanceValid(_viewport))_viewport.RenderTargetUpdateMode=SubViewport.UpdateMode.Once;
        if(_playingAttack!=null||_playingEntry!=null)
        {
            GD.Print($"[diy-vfx-preview] stop template={_playingAttack?.Template??_playingEntry?.Template} decoder={_fullscreen!=null&&GodotObject.IsInstanceValid(_fullscreen)&&_fullscreen.DecoderActive}");
            if(showStatus&&_previewStatus!=null)_previewStatus.Text="预览结束 · 可再次播放。";
        }
        _playingAttack=null;_playingEntry=null;
        SetProcess(false);
        if(_stopButton!=null)_stopButton.Disabled=true;
    }

    private void Accept()
    {
        if(_uiClosing)return;
        var value=new DiyVfxDraft(BuildAttack(),BuildEntry());
        GD.Print($"[diy-vfx-dialog] accepted attack={value.Attack?.Template??"auto"} entry={value.Entry?.Template??"auto"}");
        _accepted?.Invoke(value);
        Close();
    }

    private void Close()
    {
        if(_uiClosing)return;
        _uiClosing=true;StopPreview(false);QueueFree();
    }

    public override void _ExitTree(){StopPreview(false);}

    // Explicit screenshot fixture only: use the same OptionButtons and normal
    // Preview or Accept actions. The caller controls ordering and timing.
    internal void RunFixtureForShot(string attackId,string entryId)
    {
        _attack.Picker.Select(FindSelection(_attack.Ids,attackId));
        _entry.Picker.Select(FindSelection(_entry.Ids,entryId));
        EditorChanged(_attack);EditorChanged(_entry);
        if(_attack.Id!=null){_attack.Primary.Color=new Color("2CD8FC");_attack.Strength.Value=1.21;}
        if(_entry.Id!=null){_entry.Secondary.Color=new Color("FFC476");_entry.Strength.Value=1.19;}
        if(_entry.Enabled&&PreviewEntry()!=null)_previewEntry.EmitSignal(Button.SignalName.Pressed);
        else if(_attack.Enabled)_previewAttack.EmitSignal(Button.SignalName.Pressed);
    }
    internal void PlayAttackFixtureForShot()=>_previewAttack.EmitSignal(Button.SignalName.Pressed);
    internal void AcceptFixtureForShot()=>Accept();
}
