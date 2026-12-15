using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Race-themed name pools for spawning entities. Hundreds of names per category so
/// the same name is unlikely to appear twice in a single game. Lookup by race name
/// + gender; an unknown race falls back to Human pools. Easily expanded — just add
/// strings to the arrays.
///
/// Evil/corrupted races: Goblin and Orc have flat name pools (no surnames); Demons
/// get titles ("of the Burning Maw"); corrupted-{race} variants use the base race's
/// names with a darkening prefix ("Cursed", "Hollowed", …).
/// </summary>
public static class NameLibrary
{
    public static (string FirstName, string Surname) PickName(SeededRng rng, RaceDef race, Gender gender)
    {
        string r = race.Name;
        // Map corrupted variants to their base race for pool lookup, then prefix.
        bool corrupted = race.IsCorrupted && (r.StartsWith("Corrupted", StringComparison.OrdinalIgnoreCase));
        string lookupRace = corrupted ? r.Substring("Corrupted".Length) : r;

        var firsts = FirstNamesFor(lookupRace, gender);
        var surnames = SurnamesFor(lookupRace);
        string fn = firsts[rng.NextInt(0, firsts.Length - 1)];
        string sn = surnames.Length == 0 ? "" : surnames[rng.NextInt(0, surnames.Length - 1)];

        if (corrupted)
        {
            string[] prefixes = { "Cursed", "Hollowed", "Blackened", "Wraith", "Dread" };
            fn = prefixes[rng.NextInt(0, prefixes.Length - 1)] + " " + fn;
        }
        return (fn, sn);
    }

    private static string[] FirstNamesFor(string race, Gender gender) => race switch
    {
        "Human"  => gender == Gender.Female ? HumanFemale : HumanMale,
        "Elf"    => gender == Gender.Female ? ElfFemale   : ElfMale,
        "Dwarf"  => gender == Gender.Female ? DwarfFemale : DwarfMale,
        "Goblin" => Goblin,
        "Orc"    => Orc,
        "Demon"  => Demon,
        _        => gender == Gender.Female ? HumanFemale : HumanMale,
    };

    private static string[] SurnamesFor(string race) => race switch
    {
        "Human"  => HumanSurnames,
        "Elf"    => ElfSurnames,
        "Dwarf"  => DwarfSurnames,
        "Goblin" => Array.Empty<string>(),
        "Orc"    => OrcClans,
        "Demon"  => DemonTitles,
        _        => HumanSurnames,
    };

    // ── Humans ──────────────────────────────────────────────────────────────
    private static readonly string[] HumanMale = {
        "Aldric","Alric","Alaric","Anselm","Arden","Arken","Bartrand","Beren","Bran","Brandr",
        "Caedmon","Caius","Cedric","Conrad","Corvin","Cyrus","Darius","Davian","Domnall","Drakken",
        "Eadric","Edmund","Edric","Elias","Emeric","Erran","Faramir","Galen","Garrick","Gaven",
        "Gideon","Godfrey","Gormand","Halric","Harold","Hektor","Idric","Ivar","Jorah","Joran",
        "Kael","Kalem","Karold","Kendrick","Konrad","Lancel","Laric","Leofric","Lothar","Maric",
        "Markos","Merrick","Morten","Nicodemus","Orin","Osric","Owain","Pellinore","Percival","Quinlan",
        "Renric","Reynard","Rikard","Roderic","Ruven","Sebastian","Selwyn","Soren","Stannis","Talric",
        "Tarvic","Thandred","Theodric","Thorne","Tobias","Torvald","Ulric","Valden","Vance","Vargen",
        "Wendric","Wilhelm","Yorek","Yren","Zarek"
    };
    private static readonly string[] HumanFemale = {
        "Adelais","Alessia","Alise","Amara","Anneke","Aravelle","Astrid","Brielle","Briony","Calla",
        "Cassara","Celenya","Corwen","Daerea","Delfine","Doreen","Eira","Elena","Elina","Elsbeth",
        "Emelin","Esmeria","Fiona","Galadrin","Gilda","Halina","Helsa","Idris","Ileane","Imara",
        "Isolde","Janka","Jocelyn","Karina","Kresia","Lia","Lirien","Lyanna","Maelis","Marsa",
        "Mathilde","Mirielle","Nessa","Norra","Odelia","Othilia","Ravenna","Rhona","Riane","Rosalie",
        "Saela","Selene","Senya","Sigrid","Solwen","Tamsin","Thalessa","Verena","Wenna","Yseult",
        "Zaria"
    };
    private static readonly string[] HumanSurnames = {
        "Albright","Ashford","Blackwood","Brandwell","Brightwater","Cromwell","Darrow","Dawnseeker","Eastfield","Evermarch",
        "Falconer","Fennvale","Goodwin","Greycastle","Hartmann","Holloway","Ironheart","Karran","Lakemoor","Lockford",
        "Marshwick","Northgate","Ostfield","Pendry","Quentmark","Ravenhall","Ridgeford","Saxby","Stoneford","Stormwind",
        "Tanner","Thornblade","Underhill","Vandermark","Vasser","Wade","Westmore","Whitlock","Wycombe","Yarrow",
        "Aldenburg","Caster","Drennan","Halsworth","Loxley","Marchwood","Pellsworth","Redwine","Targaryne","Voss"
    };

    // ── Elves ──────────────────────────────────────────────────────────────
    private static readonly string[] ElfMale = {
        "Aelar","Aerendyl","Aestaeryn","Alariel","Alasthor","Allarael","Alleyl","Almarith","Alren","Aman",
        "Andrar","Aramaethor","Aranion","Arasus","Arien","Arroth","Beiro","Caelyn","Celyaen","Daelwyn",
        "Doryn","Elannil","Elrenor","Elytharion","Erdan","Erevar","Galadel","Galiron","Galen","Gildor",
        "Halamar","Heian","Hithel","Idrael","Ilrendir","Imryll","Inialos","Ithildel","Kaelyn","Kelvhan",
        "Laeriel","Laucian","Linthar","Lithra","Mythanthar","Nerimathiel","Nyathaethor","Odeniel","Oerel","Olvanir",
        "Otaehryn","Paelias","Peren","Quarion","Rhaeghar","Riardon","Rolen","Saevel","Silthar","Soveliss",
        "Suhnaal","Talyssir","Tessariel","Thallan","Tharivol","Theoros","Theren","Theriatis","Thiamis","Thraytheloth",
        "Uthemar","Valanthe","Vanuath","Varis","Yaereene","Zarendir"
    };
    private static readonly string[] ElfFemale = {
        "Adrie","Ahinar","Ahvain","Aleathirial","Althaea","Anastrianna","Andraste","Antinua","Arara","Athandriel",
        "Aelinore","Bambarel","Beiro","Briealla","Caelynn","Celyne","Chaedi","Claerel","Dara","Drusilia",
        "Elama","Elenia","Elytharra","Enna","Erona","Filaurel","Galinndan","Halia","Iesa","Ielenia",
        "Ilanis","Imeralda","Iristhel","Jarsali","Jhera","Kaitha","Keyleth","Korfel","Larethian","Laurel",
        "Leshanna","Lia","Lirael","Maiathah","Malquis","Meliamne","Mialee","Mirathiel","Naivara","Nessa",
        "Niralia","Oloriel","Pyrlana","Quelenna","Quillathe","Riardon","Sariel","Selith","Shanairra","Shava",
        "Silaqui","Soumral","Suiimere","Theirastra","Thiala","Tialaen","Traulam","Vadania","Valanthe","Valna",
        "Velindra","Verdelis","Vondali","Yaereene"
    };
    // Tolkien-inspired (NOT copied): invented surnames built from Sindarin/Quenya
    // phonetic patterns — patronymic -ion/-iel suffixes, soft consonants (l, n, r,
    // th, dh), vowel-rich roots, occasional diacritics (ë, á, ó). Place honorifics
    // use *invented* locales — none reference a canonical Tolkien city or region.
    private static readonly string[] ElfSurnames = {
        // Patronymics (-ion ≈ "son of ...")
        "Aelinwarion","Caradhion","Mírwendion","Faerondion","Tindóradion",
        "Aramirion","Galmirion","Naelondion","Thalorion","Halatirion",
        "Mirathion","Edhellion","Calanorion","Erennarion","Ostorion",
        "Lossarion","Aelnirion","Rondhellion","Anórillion","Maelorion",
        "Faelorion","Findalion","Tarendion","Beleorin","Sirannion",
        // Feminine line (-iel / -wen)
        "Calandriel","Lothuriel","Sileniel","Aelinwen","Mírwendiel",
        "Veloriel","Tindariel","Galwendwen","Nimaeliel","Aerwendiel",
        // House / place honorifics — invented locales, not canonical Tolkien
        "of Caladonor","of Eluviar","of Mírthadan","of Ostalindë","of Talavar",
        "of Nendorin","of Aelinor","of Thalondor","of Veluvar","of Galwennor",
        "of Calmindor","of Sirimnaur","of Edhelmir","of Naralondë","of Penlador",
        "of Ravadel","of Cuiviondor","of Anvaril","of Tirinval","of Lossëan"
    };

    // ── Dwarves ────────────────────────────────────────────────────────────
    private static readonly string[] DwarfMale = {
        "Adrik","Alberich","Baern","Barendd","Beloril","Brottor","Dain","Dalgal","Darrak","Delg",
        "Duergath","Dworic","Eberk","Einkil","Eldeth","Falkrunn","Fargrim","Faron","Gardain","Gilthur",
        "Gimgen","Gimli","Gimris","Glamir","Gorin","Grim","Gunnloda","Harbek","Helgar","Holdrum",
        "Imdrik","Kildrak","Korin","Krazgar","Lurgan","Marastyr","Nagring","Oloric","Orsik","Oskar",
        "Rangrim","Reirak","Rurik","Sannl","Therik","Thoradin","Thorin","Thorvald","Tordek","Traubon",
        "Travok","Ulfgar","Uthar","Vondal","Whurbin"
    };
    private static readonly string[] DwarfFemale = {
        "Amber","Artin","Audhild","Bardryn","Dagnal","Diesa","Eldeth","Falkrunn","Finellen","Gunnloda",
        "Gurdis","Helja","Hlin","Ilde","Jarana","Kathra","Kristryd","Ilde","Liftrasa","Mardred",
        "Riswynn","Sannl","Therlin","Thodris","Torbera","Tordek","Vistra","Vonara","Whurdred","Yurgunn"
    };
    private static readonly string[] DwarfSurnames = {
        "Balderk","Battlehammer","Brawnanvil","Dankil","Fireforge","Frostbeard","Gorunn","Holderhek","Ironfist","Loderr",
        "Lutgehr","Rumnaheim","Strakeln","Torunn","Ungart","Anvilhand","Beardthane","Coppervein","Deepdelver","Earthshield",
        "Forgeheart","Granitefist","Halfmark","Hammerstone","Ironbrow","Ironkeg","Karran","Mountainhold","Oakshield","Rockmane",
        "Rubymane","Silverhammer","Steelhand","Stoneborn","Stormaxe","Strongarm","Thunderbeard","Vaulthold","Wyrmslayer","Goldspike"
    };

    // ── Goblin / Orc / Demon ───────────────────────────────────────────────
    private static readonly string[] Goblin = {
        "Snik","Snurk","Grik","Grek","Wug","Zit","Krit","Pog","Twik","Skrub",
        "Nag","Nob","Nik","Bog","Bik","Yek","Yub","Sklik","Sklit","Grug",
        "Mok","Tok","Krog","Spug","Dak","Dik","Fug","Nug","Pik","Vrik",
        "Wek","Zub","Glark","Hrub","Krot","Mug","Pek","Rik","Skrot","Snug",
        "Trik","Vug","Wog","Yag","Zik","Skit","Grub","Klog","Murk","Snib"
    };
    private static readonly string[] Orc = {
        "Grommash","Drekka","Ungrim","Magrash","Korak","Throgg","Bargash","Drurk","Brak","Garok",
        "Hragga","Ulgar","Mograg","Skarn","Vorgath","Drazgar","Krug","Murog","Razgun","Throk",
        "Ulgrim","Vargosh","Wormak","Yargol","Zograth","Brughak","Charok","Dorrash","Eshgar","Frogrim",
        "Glaragh","Horuk","Karag","Lothag","Murgrim","Norax","Orgosh","Pargash","Quaroth","Rakgar",
        "Skoragh","Tarog","Urok","Vrogor","Wargrim","Xorath","Yagrak","Zothag","Brogosh","Krazgrim"
    };
    private static readonly string[] OrcClans = {
        "Bonecrusher","Skullsplitter","Bloodfang","Ironjaw","Stonebreaker","Shatterhorn","Doomhammer","Wraithfist","Tusktide","Ashclaw",
        "Wargcaller","Plaguesinger","Stormblade","Blackmaw","Redhand","Cinderblade","Dreadtongue","Gravetongue","Skarsworn","Tombseeker"
    };
    private static readonly string[] Demon = {
        "Azzakhar","Belmodar","Calzgaroth","Dralvex","Erythagor","Fhel'rakh","Gorvazon","Hexxakar","Ibragoth","Jhel'morak",
        "Kazrenax","Lorvexion","Mazzaroth","Nyxmoroth","Ozremoth","Phaerakh","Quzzaroth","Rythexor","Sazzakhar","Threxomor",
        "Uzgaroth","Vexazor","Wraithmar","Xelmorath","Yhgrazor","Zazremoth","Akathon","Belzharon","Cyzakar","Drakthar"
    };
    private static readonly string[] DemonTitles = {
        "of the Burning Maw","the Despoiler","Lord of Ash","the Bone Crowned","the Pale Flame","of Cinder Halls","the Wormtongue","of Seven Pyres","the Endless","the Fanged",
        "the Devourer","of Shattered Stars","the Whisperer","of Black Veins","the Long-Drowned","of Smoldering Wells","the Veilcutter","Marshal of Iron","of Crimson Wings","the Last Word"
    };

    // ── Realm names — race-flavored kingdom monikers ──────────────────────
    private static readonly string[] HumanKingdomNames = {
        "Westmarch","Highvale","Stormhold","Goldreach","Brightwater","Greycliff","Ironwood",
        "Northkeep","Southwatch","Eastreach","Whiteford","Rivergard","Oakshield","Stonebridge",
        "Falconcrest","Lightspire","Marrowfell","Ravenholt","Sablehold","Avenshire",
    };
    private static readonly string[] DwarfKingdomNames = {
        "Kharum-Dor","Bal-Khun","Khorgan","Az-Maraz","Ironmount","Stonehold","Deepforge",
        "Goldhall","Anvilfall","Runehold","Karak-Bar","Khrum-Khaz","Thrumvar","Ungor-Kal",
        "Drum-Bar","Granitehearth","Ironroot","Brightforge","Shaft-of-Mountains","Mithril-Crown",
    };
    /// <summary>Tolkien-flavored (NOT copied): invented Sindarin/Quenya-style place
    /// names for elven realms. Avoids canonical Lothlórien/Imladris/etc. entirely.</summary>
    private static readonly string[] ElfKingdomNames = {
        "Aelinwood","Mírthadan","Lothuriath","Talavar","Eluviar","Galwennor","Sindorin",
        "Veluvar","Calmindor","Penlador","Naralondë","Cuiviondor","Tirinval","Caladonor",
        "Anvaril","Ostalindë","Ravadel","Edhelmir","Sirimnaur","Nendorin",
    };

    /// <summary>Format a realm's name from its race + monarch's gender. Elves
    /// style themselves "Elves of X"; other races use "Kingdom of X" (male) or
    /// "Queendom of X" (female). Corrupted-mortal-race realms reuse their
    /// parent race's place-name pool.
    ///
    /// <paramref name="usedPlaces"/> tracks place names already taken by other
    /// realms so two kingdoms can't share a name. When the pool is exhausted,
    /// the function appends a Roman-numeral suffix ("Westmarch II", "Westmarch III")
    /// until the result is unique. The caller is expected to add the resulting
    /// place into the set after calling.</summary>
    public static string RealmName(SeededRng rng, RaceDef race, Gender monarchGender,
        HashSet<string>? usedPlaces = null)
    {
        bool isElven = race.Name == "Elf" || race.Name == "CorruptedElf";
        bool isDwarven = race.Name == "Dwarf" || race.Name == "CorruptedDwarf";
        string[] pool = isElven   ? ElfKingdomNames
                      : isDwarven ? DwarfKingdomNames
                                  : HumanKingdomNames;

        // Try to pick a fresh place name. Fall back to a Roman-numeral suffix
        // if every entry in the race's pool is already in use.
        string place = pool[rng.NextInt(0, pool.Length - 1)];
        if (usedPlaces != null)
        {
            for (int tries = 0; tries < 30 && usedPlaces.Contains(place); tries++)
                place = pool[rng.NextInt(0, pool.Length - 1)];
            if (usedPlaces.Contains(place))
            {
                int n = 2;
                while (usedPlaces.Contains($"{place} {Roman(n)}")) n++;
                place = $"{place} {Roman(n)}";
            }
            usedPlaces.Add(place);
        }

        if (isElven) return $"Elves of {place}";
        string prefix = monarchGender == Gender.Male ? "Kingdom" : "Queendom";
        return $"{prefix} of {place}";
    }

    /// <summary>Roman numerals up to 12 (more than enough for 9 realms × races).</summary>
    private static string Roman(int n) => n switch
    {
        2 => "II", 3 => "III", 4 => "IV", 5 => "V", 6 => "VI",
        7 => "VII", 8 => "VIII", 9 => "IX", 10 => "X", 11 => "XI", 12 => "XII",
        _ => n.ToString(),
    };
}
