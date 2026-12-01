using Robust.Shared.Configuration;

namespace Robust.Server.GameStates;

[CVarDefs]
public sealed class PvsLodCVars
{
    public static readonly CVarDef<bool> LodEnabled =
        CVarDef.Create("net.pvs_lod", true, CVar.ARCHIVE | CVar.SERVERONLY);

    public static readonly CVarDef<float> LodHalfWidth =
        CVarDef.Create("net.pvs_lod_half_width", 14.5f, CVar.ARCHIVE | CVar.SERVERONLY);

    public static readonly CVarDef<float> LodHalfHeight =
        CVarDef.Create("net.pvs_lod_half_height", 7.5f, CVar.ARCHIVE | CVar.SERVERONLY);

    public static readonly CVarDef<float> LodMargin =
        CVarDef.Create("net.pvs_lod_margin", 3f, CVar.ARCHIVE | CVar.SERVERONLY);

    public static readonly CVarDef<float> LodMaxSpeed =
        CVarDef.Create("net.pvs_lod_max_speed", 8f, CVar.ARCHIVE | CVar.SERVERONLY);

    public static readonly CVarDef<int> LodInterval =
        CVarDef.Create("net.pvs_lod_interval", 3, CVar.ARCHIVE | CVar.SERVERONLY);
}
