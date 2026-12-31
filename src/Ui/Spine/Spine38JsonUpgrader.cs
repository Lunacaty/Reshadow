using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShadowverseFan.Ui.Spine;

/// <summary>
/// 纯 C# 内存级 Spine 3.8.x JSON → Spine 4.2 JSON 无损升级器，
/// 使一代影之诗全部 374 个 Spine 3.8.97 主战者可直接由现有 spine-csharp 4.2 SkeletonJson 加载播放。
/// </summary>
public static class Spine38JsonUpgrader
{
    public static bool IsSpine38Json(string jsonText)
    {
        if (string.IsNullOrWhiteSpace(jsonText)) return false;
        int idx = jsonText.IndexOf("\"spine\"", StringComparison.Ordinal);
        if (idx < 0 || idx > 512) return false;
        int colon = jsonText.IndexOf(':', idx);
        if (colon < 0 || colon > idx + 32) return false;
        int q1 = jsonText.IndexOf('"', colon);
        if (q1 < 0 || q1 > colon + 32) return false;
        int q2 = jsonText.IndexOf('"', q1 + 1);
        if (q2 < 0 || q2 > q1 + 32) return false;
        string ver = jsonText.Substring(q1 + 1, q2 - q1 - 1);
        return ver.StartsWith("3.", StringComparison.Ordinal);
    }

    public static string UpgradeTo42(string jsonText, bool keepNormalizedBoneCurves = false)
    {
        // 使用 JsonDocument 手动构树而非 JsonNode.Parse，以兼容极少数 3.8 导出 JSON 中的重复键（如 class_1003）
        JsonObject root;
        using (var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
            root = ToMutableNode(doc.RootElement) as JsonObject;
        if (root == null) return jsonText;

        // 1) skeleton.spine -> 4.2.0
        if (root["skeleton"] is JsonObject skel)
            skel["spine"] = "4.2.0";

        // 2) bones[].transform -> inherit
        if (root["bones"] is JsonArray bones)
        {
            foreach (var bNode in bones)
            {
                if (bNode is not JsonObject b) continue;
                if (b.Remove("transform", out var tf) && tf != null)
                    b["inherit"] = tf;
            }
        }

        // 3) transform[] constraints: rotateMix/translateMix/scaleMix/shearMix -> 4.2 names
        if (root["transform"] is JsonArray tfs)
        {
            foreach (var node in tfs)
            {
                if (node is not JsonObject c) continue;
                RenameMixField(c, "rotateMix", "mixRotate");
                if (c.Remove("translateMix", out var tm) && tm != null)
                {
                    c["mixX"] = tm.DeepClone();
                    c["mixY"] = tm.DeepClone();
                }
                if (c.Remove("scaleMix", out var sm) && sm != null)
                {
                    c["mixScaleX"] = sm.DeepClone();
                    c["mixScaleY"] = sm.DeepClone();
                }
                RenameMixField(c, "shearMix", "mixShearY");
            }
        }

        // 4) path[] constraints: rotateMix/translateMix -> mixRotate/mixX/mixY
        if (root["path"] is JsonArray paths)
        {
            foreach (var node in paths)
            {
                if (node is not JsonObject p) continue;
                RenameMixField(p, "rotateMix", "mixRotate");
                if (p.Remove("translateMix", out var tm) && tm != null)
                {
                    p["mixX"] = tm.DeepClone();
                    p["mixY"] = tm.DeepClone();
                }
            }
        }

        // 3.8 linked meshes can own their deform timeline independently of
        // the parent. SkeletonJson 4.2 calls this flag "timelines".
        if (root["skins"] is JsonArray skins)
        {
            foreach (var skin in skins)
            {
                if (skin?["attachments"] is not JsonObject slots) continue;
                foreach (var slot in slots)
                {
                    if (slot.Value is not JsonObject attachments) continue;
                    foreach (var item in attachments)
                    {
                        if (item.Value is JsonObject mesh && mesh["parent"] != null
                            && mesh.Remove("deform", out var inherit) && inherit != null)
                            mesh["timelines"] = inherit;
                    }
                }
            }
        }

        // 5) animations
        if (root["animations"] is JsonObject anims)
        {
            foreach (var kv in anims)
            {
                if (kv.Value is JsonObject anim)
                    UpgradeAnimation(anim, keepNormalizedBoneCurves);
            }
        }

        return root.ToJsonString();
    }

    private static void RenameMixField(JsonObject obj, string oldName, string newName)
    {
        if (obj.Remove(oldName, out var val) && val != null)
            obj[newName] = val;
    }

    private static void UpgradeAnimation(JsonObject anim, bool keepNormalizedBoneCurves)
    {
        // 5a) slots: color -> rgba, twoColor -> rgba2
        if (anim["slots"] is JsonObject slots)
        {
            foreach (var slotKv in slots)
            {
                if (slotKv.Value is not JsonObject slotTl) continue;
                if (slotTl.Remove("color", out var colNode) && colNode is JsonArray colArr)
                {
                    UpgradeRgbaTimeline(colArr);
                    slotTl["rgba"] = colArr;
                }
                if (slotTl.Remove("twoColor", out var twoNode) && twoNode is JsonArray twoArr)
                {
                    UpgradeRgba2Timeline(twoArr);
                    slotTl["rgba2"] = twoArr;
                }
            }
        }

        // 5b) bones: rotate (angle -> value), translate/scale/shear curves
        if (anim["bones"] is JsonObject bones)
        {
            foreach (var boneKv in bones)
            {
                if (boneKv.Value is not JsonObject boneTl) continue;
                if (boneTl["rotate"] is JsonArray rotArr)
                {
                    foreach (var fn in rotArr)
                    {
                        if (fn is JsonObject f && f.Remove("angle", out var ang) && ang != null)
                            f["value"] = ang;
                    }
                    // Spine 3.8 RotateTimeline wraps every adjacent key delta to the
                    // shortest arc before both linear and Bezier interpolation.
                    // Spine 4.2's CurveTimeline1 interpolates numeric angles directly.
                    // Unwrap the identical sequence of poses before converting curves.
                    // A full 360-degree offset is pose-equivalent at a key.
                    UnwrapRotateKeys(rotArr);
                    if (!keepNormalizedBoneCurves) UpgradeScalarTimeline(rotArr, "value", 0f);
                }
                // The in-process reader understands normalized 3.8 bone
                // handles. Standalone 4.2 JSON still needs absolute handles.
                if (keepNormalizedBoneCurves) continue;
                if (boneTl["translate"] is JsonArray trArr)
                    UpgradeVec2Timeline(trArr, "x", "y", 0f, 0f);
                if (boneTl["scale"] is JsonArray scArr)
                    UpgradeVec2Timeline(scArr, "x", "y", 1f, 1f);
                if (boneTl["shear"] is JsonArray shArr)
                    UpgradeVec2Timeline(shArr, "x", "y", 0f, 0f);
            }
        }

        // 5c) deform -> attachments.<skin>.<slot>.<att>.deform
        if (anim.Remove("deform", out var deformNode) && deformNode is JsonObject deformSkins)
        {
            var attachmentsObj = anim["attachments"] as JsonObject ?? new JsonObject();
            anim["attachments"] = attachmentsObj;

            foreach (var skinKv in deformSkins)
            {
                if (skinKv.Value is not JsonObject skinSlots) continue;
                var dstSkin = attachmentsObj[skinKv.Key] as JsonObject ?? new JsonObject();
                attachmentsObj[skinKv.Key] = dstSkin;

                foreach (var slotKv in skinSlots)
                {
                    if (slotKv.Value is not JsonObject slotAtts) continue;
                    var dstSlot = dstSkin[slotKv.Key] as JsonObject ?? new JsonObject();
                    dstSkin[slotKv.Key] = dstSlot;

                    var attKeys = new List<string>();
                    foreach (var attKv in slotAtts) attKeys.Add(attKv.Key);
                    foreach (var attKey in attKeys)
                    {
                        if (!slotAtts.Remove(attKey, out var attNode) || attNode is not JsonArray frames) continue;
                        UpgradeDeformTimeline(frames);
                        var dstAtt = dstSlot[attKey] as JsonObject ?? new JsonObject();
                        dstSlot[attKey] = dstAtt;
                        dstAtt["deform"] = frames;
                    }
                }
            }
        }

        // 5d) ik timelines
        if (anim["ik"] is JsonObject iks)
        {
            foreach (var ikKv in iks)
            {
                if (ikKv.Value is JsonArray arr)
                    UpgradeVec2Timeline(arr, "mix", "softness", 1f, 0f);
            }
        }

        // 5e) transform constraint timelines
        if (anim["transform"] is JsonObject tfs)
        {
            foreach (var tfKv in tfs)
            {
                if (tfKv.Value is not JsonArray arr) continue;
                foreach (var fn in arr)
                {
                    if (fn is not JsonObject f) continue;
                    RenameMixField(f, "rotateMix", "mixRotate");
                    if (f.Remove("translateMix", out var tm) && tm != null)
                    {
                        f["mixX"] = tm.DeepClone();
                        f["mixY"] = tm.DeepClone();
                    }
                    if (f.Remove("scaleMix", out var sm) && sm != null)
                    {
                        f["mixScaleX"] = sm.DeepClone();
                        f["mixScaleY"] = sm.DeepClone();
                    }
                    RenameMixField(f, "shearMix", "mixShearY");
                }
                UpgradeMultiChannelTimeline(arr,
                    new[] { "mixRotate", "mixX", "mixY", "mixScaleX", "mixScaleY", "mixShearY" },
                    new[] { 1f, 1f, 1f, 1f, 1f, 1f });
            }
        }

        // 5f) path constraint timelines
        if (anim["path"] is JsonObject paths)
        {
            foreach (var pKv in paths)
            {
                if (pKv.Value is not JsonObject pTl) continue;
                if (pTl["position"] is JsonArray posArr)
                {
                    foreach (var fn in posArr)
                        if (fn is JsonObject f && f.Remove("position", out var pv) && pv != null)
                            f["value"] = pv;
                    UpgradeScalarTimeline(posArr, "value", 0f);
                }
                if (pTl["spacing"] is JsonArray spArr)
                {
                    foreach (var fn in spArr)
                        if (fn is JsonObject f && f.Remove("spacing", out var sv) && sv != null)
                            f["value"] = sv;
                    UpgradeScalarTimeline(spArr, "value", 0f);
                }
                if (pTl["mix"] is JsonArray mixArr)
                {
                    foreach (var fn in mixArr)
                    {
                        if (fn is not JsonObject f) continue;
                        RenameMixField(f, "rotateMix", "mixRotate");
                        if (f.Remove("translateMix", out var tm) && tm != null)
                        {
                            f["mixX"] = tm.DeepClone();
                            f["mixY"] = tm.DeepClone();
                        }
                    }
                    UpgradeMultiChannelTimeline(mixArr, new[] { "mixRotate", "mixX", "mixY" }, new[] { 1f, 1f, 1f });
                }
            }
        }
    }

    private static void UnwrapRotateKeys(JsonArray frames)
    {
        // Match the original 3.8 RotateTimeline.Apply normalization convention:
        // the shortest delta lies in [-180,180); at the half-turn tie it uses -180.
        if (frames.Count < 2) return;
        float previousRaw = 0f;
        int turnsOffset = 0;
        bool first = true;
        foreach (var node in frames)
        {
            if (node is not JsonObject frame) continue;
            float raw = GetFloat(frame, "value", 0f);
            if (first)
            {
                previousRaw = raw;
                first = false;
                continue;
            }
            float delta = raw - previousRaw;
            // Use the actual 3.8 runtime's half-turn tie, not C# remainder.
            turnsOffset -= (16384 - (int)(16384.499999999996 - (double)(delta / 360f))) * 360;
            // Keep offsets in integral turns to avoid drift; preserve JsonValue's
            // double type used by GetFloat when it converts the Bezier handles.
            if (turnsOffset != 0) frame["value"] = (double)(raw + turnsOffset);
            previousRaw = raw;
        }
    }

    private static void UpgradeScalarTimeline(JsonArray frames, string key, float defaultVal)
    {
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f0) continue;
            if (!TryExtract38Curve(f0, out float cx1, out float cy1, out float cx2, out float cy2)) continue;
            if (i + 1 >= frames.Count || frames[i + 1] is not JsonObject f1) continue;

            float t0 = GetFloat(f0, "time", 0f);
            float t1 = GetFloat(f1, "time", 0f);
            float v0 = GetFloat(f0, key, defaultVal);
            float v1 = GetFloat(f1, key, defaultVal);

            f0["curve"] = MakeBezierArray(t0, t1, cx1, cy1, cx2, cy2, (v0, v1));
        }
    }

    private static void UpgradeVec2Timeline(JsonArray frames, string k0, string k1, float d0, float d1)
    {
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f0) continue;
            if (!TryExtract38Curve(f0, out float cx1, out float cy1, out float cx2, out float cy2)) continue;
            if (i + 1 >= frames.Count || frames[i + 1] is not JsonObject f1) continue;

            float t0 = GetFloat(f0, "time", 0f);
            float t1 = GetFloat(f1, "time", 0f);
            float a0 = GetFloat(f0, k0, d0), a1 = GetFloat(f1, k0, d0);
            float b0 = GetFloat(f0, k1, d1), b1 = GetFloat(f1, k1, d1);

            f0["curve"] = MakeBezierArray(t0, t1, cx1, cy1, cx2, cy2, (a0, a1), (b0, b1));
        }
    }

    private static void UpgradeMultiChannelTimeline(JsonArray frames, string[] keys, float[] defaults)
    {
        var pairs = new (float, float)[keys.Length];
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f0) continue;
            if (!TryExtract38Curve(f0, out float cx1, out float cy1, out float cx2, out float cy2)) continue;
            if (i + 1 >= frames.Count || frames[i + 1] is not JsonObject f1) continue;

            float t0 = GetFloat(f0, "time", 0f);
            float t1 = GetFloat(f1, "time", 0f);
            for (int c = 0; c < keys.Length; c++)
                pairs[c] = (GetFloat(f0, keys[c], defaults[c]), GetFloat(f1, keys[c], defaults[c]));

            f0["curve"] = MakeBezierArray(t0, t1, cx1, cy1, cx2, cy2, pairs);
        }
    }

    private static void UpgradeDeformTimeline(JsonArray frames)
    {
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f0) continue;
            if (!TryExtract38Curve(f0, out float cx1, out float cy1, out float cx2, out float cy2)) continue;
            if (i + 1 >= frames.Count || frames[i + 1] is not JsonObject f1) continue;

            float t0 = GetFloat(f0, "time", 0f);
            float t1 = GetFloat(f1, "time", 0f);
            f0["curve"] = MakeBezierArray(t0, t1, cx1, cy1, cx2, cy2, (0f, 1f));
        }
    }

    private static void UpgradeRgbaTimeline(JsonArray frames)
    {
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f0) continue;
            if (!TryExtract38Curve(f0, out float cx1, out float cy1, out float cx2, out float cy2)) continue;
            if (i + 1 >= frames.Count || frames[i + 1] is not JsonObject f1) continue;

            float t0 = GetFloat(f0, "time", 0f);
            float t1 = GetFloat(f1, "time", 0f);
            ParseHexRgba(f0["color"]?.GetValue<string>(), out float r0, out float g0, out float b0, out float a0);
            ParseHexRgba(f1["color"]?.GetValue<string>(), out float r1, out float g1, out float b1, out float a1);

            f0["curve"] = MakeBezierArray(t0, t1, cx1, cy1, cx2, cy2, (r0, r1), (g0, g1), (b0, b1), (a0, a1));
        }
    }

    private static void UpgradeRgba2Timeline(JsonArray frames)
    {
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f0) continue;
            if (!TryExtract38Curve(f0, out float cx1, out float cy1, out float cx2, out float cy2)) continue;
            if (i + 1 >= frames.Count || frames[i + 1] is not JsonObject f1) continue;

            float t0 = GetFloat(f0, "time", 0f);
            float t1 = GetFloat(f1, "time", 0f);
            ParseHexRgba(f0["light"]?.GetValue<string>(), out float r0, out float g0, out float b0, out float a0);
            ParseHexRgba(f1["light"]?.GetValue<string>(), out float r1, out float g1, out float b1, out float a1);
            ParseHexRgb(f0["dark"]?.GetValue<string>(), out float dr0, out float dg0, out float db0);
            ParseHexRgb(f1["dark"]?.GetValue<string>(), out float dr1, out float dg1, out float db1);

            f0["curve"] = MakeBezierArray(t0, t1, cx1, cy1, cx2, cy2,
                (r0, r1), (g0, g1), (b0, b1), (a0, a1), (dr0, dr1), (dg0, dg1), (db0, db1));
        }
    }

    /// <summary>
    /// 解析 Spine 3.8 帧的 curve / c2 / c3 / c4（并移除 c2/c3/c4）；
    /// 若为 Bezier 曲线返回 true，若为 linear 或 stepped 返回 false。
    /// </summary>
    private static bool TryExtract38Curve(JsonObject frame, out float cx1, out float cy1, out float cx2, out float cy2)
    {
        cx1 = 0f; cy1 = 0f; cx2 = 1f; cy2 = 1f;
        bool hasC2 = frame.Remove("c2", out var c2Node);
        bool hasC3 = frame.Remove("c3", out var c3Node);
        bool hasC4 = frame.Remove("c4", out var c4Node);

        if (!frame.TryGetPropertyValue("curve", out var curveNode) || curveNode == null)
            return false;

        if (curveNode is JsonValue cv)
        {
            if (cv.TryGetValue<string>(out var s))
            {
                if (string.Equals(s, "stepped", StringComparison.Ordinal))
                    return false; // 4.2 直接保留 "stepped"
                frame.Remove("curve");
                return false;
            }
            if (cv.TryGetValue<double>(out var num))
            {
                frame.Remove("curve");
                cx1 = (float)num;
                cy1 = hasC2 && c2Node is JsonValue v2 && v2.TryGetValue<double>(out var d2) ? (float)d2 : 0f;
                cx2 = hasC3 && c3Node is JsonValue v3 && v3.TryGetValue<double>(out var d3) ? (float)d3 : 1f;
                cy2 = hasC4 && c4Node is JsonValue v4 && v4.TryGetValue<double>(out var d4) ? (float)d4 : 1f;
                return true;
            }
        }
        else if (curveNode is JsonArray arr && arr.Count == 4)
        {
            // 兼容 Spine 3.7 遗留 [cx1, cy1, cx2, cy2] 归一化数组
            frame.Remove("curve");
            cx1 = arr[0]?.GetValue<float>() ?? 0f;
            cy1 = arr[1]?.GetValue<float>() ?? 0f;
            cx2 = arr[2]?.GetValue<float>() ?? 1f;
            cy2 = arr[3]?.GetValue<float>() ?? 1f;
            return true;
        }
        return false;
    }

    private static JsonArray MakeBezierArray(float t0, float t1, float cx1, float cy1, float cx2, float cy2, params (float v0, float v1)[] channels)
    {
        var arr = new JsonArray();
        float dt = t1 - t0;
        float bx1 = t0 + dt * cx1;
        float bx2 = t0 + dt * cx2;
        for (int i = 0; i < channels.Length; i++)
        {
            float dv = channels[i].v1 - channels[i].v0;
            arr.Add(bx1);
            arr.Add(channels[i].v0 + dv * cy1);
            arr.Add(bx2);
            arr.Add(channels[i].v0 + dv * cy2);
        }
        return arr;
    }

    private static float GetFloat(JsonObject obj, string key, float fallback)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<double>(out var d))
            return (float)d;
        return fallback;
    }

    private static void ParseHexRgba(string hex, out float r, out float g, out float b, out float a)
    {
        r = g = b = a = 1f;
        if (string.IsNullOrEmpty(hex) || hex.Length < 6) return;
        r = HexByte(hex, 0) / 255f;
        g = HexByte(hex, 2) / 255f;
        b = HexByte(hex, 4) / 255f;
        a = hex.Length >= 8 ? HexByte(hex, 6) / 255f : 1f;
    }

    private static void ParseHexRgb(string hex, out float r, out float g, out float b)
    {
        r = g = b = 0f;
        if (string.IsNullOrEmpty(hex) || hex.Length < 6) return;
        r = HexByte(hex, 0) / 255f;
        g = HexByte(hex, 2) / 255f;
        b = HexByte(hex, 4) / 255f;
    }

    private static int HexByte(string s, int offset)
        => int.TryParse(s.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static JsonNode ToMutableNode(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var p in el.EnumerateObject())
                    obj[p.Name] = ToMutableNode(p.Value);
                return obj;
            case JsonValueKind.Array:
                var arr = new JsonArray();
                foreach (var item in el.EnumerateArray())
                    arr.Add(ToMutableNode(item));
                return arr;
            case JsonValueKind.String:
                return JsonValue.Create(el.GetString());
            case JsonValueKind.Number:
                // 统一存为 double，避免 System.Text.Json.Nodes.JsonValue.TryGetValue<double>() 对整数 0/1 返回 false！
                return JsonValue.Create(el.GetDouble());
            case JsonValueKind.True:
                return JsonValue.Create(true);
            case JsonValueKind.False:
                return JsonValue.Create(false);
            default:
                return null;
        }
    }
}
