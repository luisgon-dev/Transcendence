namespace Transcendence.Service.Core.Services.Draft;
internal static class DraftCapabilityCatalog
{
    private static HashSet<string> Aliases(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Reviewed = Aliases(
        "Aatrox Ahri Akali Akshan Alistar Ambessa Amumu Anivia Annie Aphelios Ashe AurelionSol Aurora Azir Bard Belveth Blitzcrank Brand Braum Briar Caitlyn Camille Cassiopeia Chogath Corki Darius Diana Draven DrMundo Ekko Elise Evelynn Ezreal Fiddlesticks Fiora Fizz Galio Gangplank Garen Gnar Gragas Graves Gwen Hecarim Heimerdinger Hwei Illaoi Irelia Ivern Janna JarvanIV Jax Jayce Jhin Jinx Kaisa Kalista Karma Karthus Kassadin Katarina Kayle Kayn Kennen Khazix Kindred Kled KogMaw KSante Leblanc LeeSin Leona Lillia Lissandra Lucian Lulu Lux Malphite Malzahar Maokai MasterYi Mel Milio MissFortune Mordekaiser Morgana Naafiri Nami Nasus Nautilus Neeko Nidalee Nilah Nocturne Nunu Olaf Orianna Ornn Pantheon Poppy Pyke Qiyana Quinn Rakan Rammus RekSai Rell Renata Renekton Rengar Riven Rumble Ryze Samira Sejuani Senna Seraphine Sett Shaco Shen Shyvana Singed Sion Sivir Skarner Smolder Sona Soraka Swain Sylas Syndra TahmKench Taliyah Talon Taric Teemo Thresh Tristana Trundle Tryndamere TwistedFate Twitch Udyr Urgot Varus Vayne Veigar Velkoz Vex Vi Viego Viktor Vladimir Volibear Warwick Xayah Xerath XinZhao Yasuo Yone Yorick Yuumi Zac Zed Zeri Ziggs Zilean Zoe Zyra MonkeyKing Wukong Yunara Zaahen");

    private static readonly HashSet<string> Frontline = Aliases(
        "Aatrox Alistar Ambessa Amumu Blitzcrank Braum Camille Chogath Darius DrMundo Galio Garen Gnar Gragas Hecarim Illaoi JarvanIV Jax Kled KSante Leona Malphite Maokai Mordekaiser Nasus Nautilus Nunu Olaf Ornn Poppy Rammus RekSai Rell Renekton Sett Shen Shyvana Singed Sion Skarner Swain TahmKench Taric Trundle Udyr Urgot Vi Volibear Warwick XinZhao Zac MonkeyKing Wukong Zaahen");

    private static readonly HashSet<string> Engage = Aliases(
        "Ahri Alistar Amumu Ashe Blitzcrank Camille Diana Fiddlesticks Galio Gnar Gragas Hecarim JarvanIV Kalista Kennen Kled Leona Lissandra Malphite Maokai Nautilus Neeko Nocturne Nunu Ornn Pantheon Poppy Pyke Rakan Rammus RekSai Rell Sejuani Seraphine Shen Sion Skarner TahmKench Taliyah Thresh Vi Volibear Warwick Zac MonkeyKing Wukong Yone");

    private static readonly HashSet<string> Peel = Aliases(
        "Alistar Anivia Ashe Bard Blitzcrank Braum Galio Gragas Ivern Janna Karma Kindred KSante Lulu Lux Milio Morgana Nami Nautilus Orianna Poppy Renata Senna Seraphine Sett Shen Sona Soraka TahmKench Taric Thresh Zilean Zyra");

    private static readonly HashSet<string> Scaling = Aliases(
        "Anivia Aphelios AurelionSol Azir Cassiopeia Corki Fiora Gangplank Gwen Jax Jinx Kaisa Karthus Kassadin Kayle Kindred KogMaw MasterYi Nasus Ryze Senna Sivir Smolder Sona Tristana Twitch Vayne Veigar Viktor Vladimir Xayah Yone Zeri Ziggs Yunara");

    public static (bool Reviewed, string[] Capabilities) Lookup(string alias)
    {
        if (!Reviewed.Contains(alias)) return (false, []);
        var tags = new List<string>(4);
        if (Frontline.Contains(alias)) tags.Add("FRONTLINE");
        if (Engage.Contains(alias)) tags.Add("ENGAGE");
        if (Peel.Contains(alias)) tags.Add("PEEL");
        if (Scaling.Contains(alias)) tags.Add("SCALING");
        return (true, tags.ToArray());
    }
}
