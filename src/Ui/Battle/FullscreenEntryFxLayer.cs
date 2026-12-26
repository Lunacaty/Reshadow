using System;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>One absolute screen-space cinematic; no board or hand transform.</summary>
internal partial class FullscreenEntryFxLayer : Control
{
    private EntryFxProfile? _profile;
    private float _progress, _fallbackElapsed;
    private VfxPolishCanvas _polish;
    private ExtendedFullscreenAtmosphere _atmosphere;
    private bool _atmosphereShown;
    private VideoStreamPlayer _video;
    private bool _running, _videoMode, _videoReady, _mediaFinished, _pulse;
    private double _duration=4.0, _startupElapsed, _stalledElapsed, _lastPosition;
    private int _boundary;
    private bool _diagnostics;

    internal bool Running=>_running;
    internal float Progress=>_progress;
    internal bool UsingVideo=>_videoMode;
    internal bool DecoderActive=>_video?.Stream!=null && _video.IsPlaying();
    internal double MediaPosition=>_video?.StreamPosition??0;
    internal bool ConsumeProgressPulse()
    {
        bool p=_pulse; _pulse=false;return p;
    }

    internal static string MediaPath(string template)=>template switch
    {
        "full_gate" or "full_rift" or "full_eclipse" or "full_cathedral" or
        "full_grimoire" or "full_dragon_storm" or
        "full_aurora" or "full_sigil_forge" or "full_tidal_maelstrom" or
        "full_crystal_bloom" or "full_sword_ascension" or "full_phoenix" =>
            "res://src/Ui/Artwork/FullscreenVfx/"+template+".ogv",
        _ => null,
    };

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        _diagnostics=Array.Exists(OS.GetCmdlineUserArgs(), x=>x.StartsWith("--vfx-shot=",StringComparison.Ordinal));
        _polish = new VfxPolishCanvas{Paint=canvas=>
        {
            if(!_videoMode && _profile is {} fx && !ExtendedFullscreenFx.IsSupported(fx.Template))
                VfxDetailOverlay.Full(canvas,fx.Template,Size,fx.Primary,fx.Secondary,_progress,fx.Strength);
        }};
        AddChild(_polish);
        if(!Array.Exists(OS.GetCmdlineUserArgs(),x=>x=="--legacy-fullscreen-atmosphere"))
        {
            _atmosphere=new ExtendedFullscreenAtmosphere();
            AddChild(_atmosphere);_atmosphere.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }
        Hide();
        SetProcess(false);
    }

    internal void Begin(EntryFxProfile profile)
    {
        ClearFx();
        _profile=profile;
        _running=true;
        _progress=0; _fallbackElapsed=0; _boundary=0;
        _startupElapsed=_stalledElapsed=_lastPosition=0; _duration=4;
        _mediaFinished=false;
        Show();
        SetProcess(true);
        string path=MediaPath(profile.Template);
        if(DisplayServer.GetName()!="headless" && path!=null &&
            !Array.Exists(OS.GetCmdlineUserArgs(),x=>x=="--legacy-fullscreen-vfx"))
        {
            try
            {
                if(ResourceLoader.Exists(path) && ResourceLoader.Load<VideoStream>(path) is {} stream)
                {
                    if(_video==null)
                    {
                        _video=new VideoStreamPlayer{Expand=true,Loop=false,VolumeDb=-80f,
                            MouseFilter=MouseFilterEnum.Ignore,SelfModulate=new Color(1,1,1,0)};
                        _video.Finished+=()=>_mediaFinished=true;
                        AddChild(_video);
                        _video.Position=Vector2.Zero;
                        _video.Size=Vector2.One;
                    }
                    _video.Stream=stream;
                    _videoMode=true;
                    _video.Play();
                    double len=_video.GetStreamLength();
                    if(double.IsFinite(len) && len>3.5 && len<4.5)_duration=len;
                    if(_diagnostics)GD.Print($"[full-media] begin template={profile.Template} duration={_duration:F3} decoder={DecoderActive}");
                    Redraw();
                    return;
                }
            }
            catch(Exception ex){GD.PushWarning($"Fullscreen VFX {profile.Template}: {ex.Message}");}
        }
        // Every catalogued cinematic has an authored movie. Procedural art is a
        // safety fallback only, not a second production presentation domain.
        FallBack(DisplayServer.GetName()=="headless" ? "headless" :
            Array.Exists(OS.GetCmdlineUserArgs(),x=>x=="--legacy-fullscreen-vfx") ?
                "explicit diagnostic legacy mode" : "unavailable video resource");
    }

    private void StopDecoder()
    {
        if(_video!=null)
        {
            _video.Stop();
            _video.Stream=null;
        }
        _videoMode=false;_videoReady=false;_mediaFinished=false;
    }

    private void FallBack(string why)
    {
        StopDecoder();
        // If a stream stalls after a partial play, keep its established reveal
        // progress; never rewind/prematurely reveal the hidden piece.
        _fallbackElapsed=_progress*Mathf.Max(.1f,_profile?.Duration??1f);
        if(_diagnostics)GD.Print($"[full-media] fallback template={_profile?.Template} reason={why} progress={_progress:F3}");
        Redraw();
    }

    private void Advance(float p)
    {
        if(p>_progress+1e-6f){_progress=Mathf.Clamp(p,0f,1f);_pulse=true;}
        if(_diagnostics && _videoReady)
        {
            float[] boundaries=[.12f,.45f,.78f,.98f];
            if(_boundary<boundaries.Length && _progress>=boundaries[_boundary])
            {
                var texture=_video.GetVideoTexture();
                GD.Print($"[full-media] boundary template={_profile?.Template} progress={_progress:F3} position={_video.StreamPosition:F3} frame={texture?.GetWidth()}x{texture?.GetHeight()} playing={DecoderActive}");
                _boundary++;
            }
        }
        Redraw();
    }

    private void Redraw()
    {
        _atmosphereShown=false;
        if(_atmosphere!=null)
        {
            if(_running&&!_videoMode&&_profile is {} fx&&ExtendedFullscreenAtmosphere.Supports(fx.Template))
                _atmosphereShown=_atmosphere.Present(fx,_progress);
            else _atmosphere.Clear();
        }
        _polish?.QueueRedraw();QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if(!_running || _profile is not {} fx)return;
        if(_videoMode && _video!=null)
        {
            _startupElapsed+=delta;
            double pos=_video.StreamPosition;
            if(_mediaFinished && _videoReady)
            {
                Advance(1f); _running=false;
                if(_diagnostics)GD.Print($"[full-media] ended template={fx.Template} position={_lastPosition:F3}");
                return;
            }
            if(!_videoReady && pos>.035 && _video.GetVideoTexture() is {} tex
                && tex.GetWidth()>0 && tex.GetHeight()>0)
            {
                _videoReady=true;
                if(_diagnostics)GD.Print($"[full-media] ready template={fx.Template} position={pos:F3} frame={tex.GetWidth()}x{tex.GetHeight()}");
            }
            if(!_videoReady)
            {
                if(_startupElapsed>.65 || _mediaFinished)FallBack("no decoded frame");
                return;
            }
            if(pos>_lastPosition+.0001){_lastPosition=pos;_stalledElapsed=0;}
            else _stalledElapsed+=delta;
            if(_stalledElapsed>.8 || (!_video.IsPlaying() && !_mediaFinished))
            {FallBack("decoder stopped/stalled");return;}
            Advance((float)(pos/_duration));
            if(_progress>=1f){_running=false;}
            return;
        }
        _fallbackElapsed+=(float)delta;
        Advance(_fallbackElapsed/Mathf.Max(.1f,fx.Duration));
        if(_progress>=1f)_running=false;
    }

    public void ClearFx()
    {
        _running=false; _profile=null; _progress=0; _pulse=false;
        StopDecoder(); Hide(); SetProcess(false);Redraw();
    }

    public override void _ExitTree(){StopDecoder();_atmosphere?.Clear();}

    public override void _Draw()
    {
        if(_profile is not {} fx || Size.X<=0 || Size.Y<=0)return;
        if(_videoMode)
        {
            if(!_videoReady || _video?.GetVideoTexture() is not {} frame)return;
            // These supplied videos are opaque complete worlds, not an alpha
            // overlay. Fill the whole fullscreen canvas with aspect cover and
            // blend only the ends so no abrupt background cut is invented.
            float opacity=Mathf.SmoothStep(0f,.12f,_progress)*(1f-Mathf.SmoothStep(.78f,1f,_progress));
            Vector2 source=frame.GetSize();
            if(source.X<=0||source.Y<=0)return;
            float scale=Mathf.Max(Size.X/source.X,Size.Y/source.Y);
            Vector2 drawn=source*scale;
            DrawTextureRect(frame,new Rect2((Size-drawn)*.5f,drawn),false,new Color(1,1,1,opacity));
            return;
        }
        float cover=Mathf.SmoothStep(0f,.18f,_progress)*(1f-Mathf.SmoothStep(.72f,1f,_progress));
        DrawRect(new Rect2(Vector2.Zero,Size),new Color(fx.Primary.Darkened(.94f),cover));
        if(_atmosphereShown)return;
        if(!ExtendedFullscreenFx.Draw(this,fx.Template,Size,fx.Primary,fx.Secondary,_progress,fx.Strength))
            EntryFxLibrary.DrawFull(this,fx.Template,Size,fx.Primary,fx.Secondary,_progress,fx.Strength);
    }
}
