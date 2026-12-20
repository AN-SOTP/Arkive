namespace Arkive.Core.Audio;

internal static class MusicLocation
{
    // Descriptive labels for level volumes, not soundtrack titles. They are only
    // applied after the event has been resolved in that specific zone.
    internal static string? Title(string name, MusicReference[] links)
    {
        var scenes = links.Select(r => r.Scene).OfType<string>().Distinct().ToArray();
        if (links.All(r => r.IsScene) && scenes is [var scene])
            return name switch
            {
                "bgm_global_niatown_mscene16_songofsunset" => scene + " · Song of Sunset",
                "bgm_niatown_mscene16_niasong_albion" => scene + " · Opening",
                _ => scene
            };
        if (links.All(r => r.IsScene))
            return name switch
            {
                "bgm_berntown_mscene01_thecapital" when links.Any(r => r.Zone == 11102) => "Vern Castle · The capital",
                "bgm_berntown_mscene08_meetadel" when links.Any(r => r.Zone == 11102) => "Vern Castle · Meeting Adel",
                _ => null
            };
        var area = links.FirstOrDefault(r => !r.IsScene && r.Zone is 10501 or 11102 or 11401 or 11001 or 10201 or 50143);
        if (area == null) return null;
        string? description = (area.Zone, name) switch
        {
            (10501, "bgm_aryanorb_m01_all") => "City theme",
            (10501, "bgm_aryanorb_m02_hanginggardens") => "Hanging Gardens",
            (10501, "bgm_aryanorb_m03_grandtemple") => "Grand Temple",
            (10501, "bgm_aryanorb_m04_gtemple_repentance") => "Repentance Chamber",
            (10501, "bgm_aryanorb_m05_libraryoffame") => "Library of Fame",
            (10501, "bgm_aryanorb_m07_ninaveroom") => "Nineveh’s room",
            (10501, "bgm_aryanorb_m08_indoor") => "Indoors",
            (10501, "bgm_aryanorb_m09_waterqualitylab") => "Water Quality Lab",
            (10501, "bgm_aryanorb_m10_lightenergylab") => "Light Energy Lab",
            (10501, "bgm_aryanorb_m11_office") => "Azakiel’s office",
            (11102, "bgm_berntown_m00") => "City theme",
            (11102, "bgm_berntown_m01_office") => "Office",
            (11102, "bgm_berntown_m02_neriapub") => "Neria’s tavern",
            (11102, "bgm_berntown_m03_market") => "Market",
            (11102, "bgm_berntown_m04_center") => "City center",
            (11102, "bgm_berntown_m05_magic") => "Magick",
            (11102, "bgm_berntown_m06_airdalin") => "Ealyn",
            (11401, "bgm_niatown_m01_full") => "Outdoors",
            (11401, "bgm_niatown_m02_niapub") => "Tavern",
            (11401, "bgm_niatown_m03_niaroom") => "Nia’s room",
            (11401, "bgm_niatown_m04_alter") => "Altar",
            (11401, "bgm_niatown_m05_prison") => "Prison",
            (11001, "bgm_movillage_m00") => "Village theme",
            (11001, "bgm_movillage_m01_in") => "Entrance",
            (10201, "bgm_atmf_a_m03_in") => "Area theme",
            (50143, "bgm_indigois_m02_field_shallows") => "Shallows",
            (50143, "bgm_indigois_m03_deeps") => "Deep water",
            _ => null
        };
        return description == null ? null : $"{area.Place} · {description}";
    }
}
