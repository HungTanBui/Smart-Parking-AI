using System.Text.Json;

namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Well-known places users name instead of a district ("gần KTX khu B", "gần chợ Bến Thành") → coordinates, so
/// get_parking_lots can search around them. Offline on purpose: the demo never depends on a geocoding API.
/// Two sources: the hand-checked list below (wins on a name clash) and Data/Landmarks.json – the 5,000 best-known
/// places of the 5 cities, generated from OpenStreetMap by tools/landmarks/build_landmarks.py (© OpenStreetMap contributors, ODbL).
/// </summary>
public static class Landmarks
{
    public sealed record Landmark(string Name, GeoPoint Point, string[] Aliases);

    private static Landmark L(string name, double lat, double lng, params string[] aliases) => new(name, new GeoPoint(lat, lng), [name, .. aliases]);

    private static readonly Landmark[] HandPicked =
    [
        // TP.HCM
        L("KTX khu A ĐHQG-HCM", 10.8782, 106.8062, "ký túc xá khu A", "KTX khu A"),
        L("KTX khu B ĐHQG-HCM", 10.8823, 106.7826, "ký túc xá khu B", "KTX khu B"),
        L("Làng Đại học Quốc gia TP.HCM", 10.8700, 106.8030, "làng đại học", "ĐHQG-HCM", "ĐHQG TP.HCM", "đại học quốc gia TP.HCM"),
        L("Trường Đại học FPT TP.HCM", 10.8411, 106.8099, "ĐH FPT TP.HCM", "FPT University HCM",
            "ĐH FPT quận 9", "ĐH FPT Thủ Đức", "FPT quận 9", "FPT Thủ Đức"),
        L("Khu Công nghệ cao TP.HCM", 10.8450, 106.7950, "khu công nghệ cao", "khu CNC", "SHTP"),
        // FPT Software campuses – coordinates from OpenStreetMap (plain buildings there, so the generator ranks them out)
        L("FPT Software F-Town 1", 10.8510, 106.7980, "F-Town 1", "FTown 1", "F Town 1"),
        L("FPT Software F-Town 2", 10.8505, 106.7984, "F-Town 2", "FTown 2", "F Town 2"),
        L("FPT Software F-Town 3", 10.8357, 106.8074, "F-Town 3", "FTown 3", "F Town 3"),
        L("Khu FPT Software F-Town", 10.8508, 106.7982, "F-Town", "FTown", "FPT Software HCM", "FPT Software Hồ Chí Minh", "FSoft HCM"),
        L("Chợ Bến Thành", 10.7725, 106.6980, "Bến Thành"),
        L("Nhà thờ Đức Bà", 10.7798, 106.6990, "nhà thờ Đức Bà", "Bưu điện Thành phố"),
        L("Phố đi bộ Nguyễn Huệ", 10.7740, 106.7038, "phố đi bộ", "phố đi bộ Nguyễn Huệ"),
        L("Dinh Độc Lập", 10.7770, 106.6953, "Hội trường Thống Nhất"),
        L("Bitexco Financial Tower", 10.7716, 106.7044, "Bitexco"),
        L("Landmark 81", 10.7949, 106.7218, "Vinhomes Central Park"),
        L("Sân bay Tân Sơn Nhất", 10.8188, 106.6519, "Tân Sơn Nhất", "sân bay TSN"),
        L("Bệnh viện Chợ Rẫy", 10.7578, 106.6594, "Chợ Rẫy", "BV Chợ Rẫy"),
        L("Trường Đại học Bách khoa TP.HCM", 10.7726, 106.6578, "ĐH Bách khoa", "Bách khoa TP.HCM"),
        L("Chợ Bình Tây", 10.7497, 106.6510, "chợ Lớn"),
        L("Sân vận động Thống Nhất", 10.7605, 106.6633, "SVĐ Thống Nhất"),
        L("Công viên Đầm Sen", 10.7676, 106.6375, "Đầm Sen"),
        // AEON Mall – OSM has them only as bus stops / plain buildings, so the generator misses them. "EON": common typo.
        L("AEON Mall Tân Phú Celadon", 10.8016, 106.6173, "AEON Mall Tân Phú", "AEON Tân Phú", "AEON Celadon", "EON Mall Tân Phú", "EON Tân Phú"),
        L("AEON Mall Bình Tân", 10.7437, 106.6130, "AEON Bình Tân", "EON Mall Bình Tân", "EON Bình Tân"),
        L("AEON Mall Bình Dương", 10.9325, 106.7114, "AEON Bình Dương", "AEON Canary", "EON Mall Bình Dương"),
        // Hà Nội
        L("Hồ Hoàn Kiếm", 21.0288, 105.8525, "Hồ Gươm", "hồ Hoàn Kiếm"),
        L("Lăng Chủ tịch Hồ Chí Minh", 21.0368, 105.8346, "Lăng Bác", "quảng trường Ba Đình"),
        L("Văn Miếu – Quốc Tử Giám", 21.0277, 105.8355, "Văn Miếu"),
        L("Bệnh viện Bạch Mai", 21.0013, 105.8410, "Bạch Mai", "BV Bạch Mai"),
        L("Sân bay Nội Bài", 21.2187, 105.8042, "Nội Bài"),
        L("Trường Đại học FPT Hà Nội", 21.0124, 105.5253, "ĐH FPT Hòa Lạc", "ĐH FPT Hà Nội"),
        L("AEON Mall Long Biên", 21.0272, 105.8995, "AEON Long Biên", "EON Mall Long Biên", "EON Long Biên"),
        L("AEON Mall Hà Đông", 20.9895, 105.7506, "AEON Hà Đông", "EON Mall Hà Đông", "EON Hà Đông"),
        // Đà Nẵng
        L("Cầu Rồng", 16.0612, 108.2272),
        L("Chợ Hàn", 16.0681, 108.2244),
        L("Biển Mỹ Khê", 16.0610, 108.2470, "Mỹ Khê"),
        L("Sân bay Đà Nẵng", 16.0439, 108.1994),
        L("AEON Mall Đà Nẵng", 16.0666, 108.2042, "AEON Đà Nẵng", "EON Mall Đà Nẵng"),
        L("Đại học FPT Đà Nẵng", 15.9689, 108.2609, "ĐH FPT Đà Nẵng", "FPT City"),
        // Cần Thơ
        L("Bến Ninh Kiều", 10.0337, 105.7878),
        L("Trường Đại học Cần Thơ", 10.0299, 105.7706, "ĐH Cần Thơ"),
        L("Đại học FPT Cần Thơ", 10.0125, 105.7324, "ĐH FPT Cần Thơ"),
        // Quy Nhơn
        L("Đại học FPT Quy Nhơn", 13.8039, 109.2191, "ĐH FPT Quy Nhơn"),
    ];

    private sealed record GeneratedFile(GeneratedPlace[] Places);
    private sealed record GeneratedPlace(string Name, double Lat, double Lng, string[]? Aliases);

    private static IEnumerable<Landmark> LoadGenerated()
    {
        using var stream = typeof(Landmarks).Assembly.GetManifestResourceStream("Landmarks.json")
                           ?? throw new InvalidOperationException("Embedded resource Landmarks.json is missing.");
        var file = JsonSerializer.Deserialize<GeneratedFile>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        return file.Places.Select(p => new Landmark(p.Name, new GeoPoint(p.Lat, p.Lng), [p.Name, .. p.Aliases ?? []]));
    }

    /// <summary>Every searchable name once: hand-picked first, then the generated places in fame order (ties keep this order).</summary>
    private static readonly (string Alias, Landmark Place)[] Index =
        HandPicked.Concat(LoadGenerated())
            .SelectMany(p => p.Aliases.Select(a => (Alias: TextSearch.Abbreviate(TextSearch.Fold(a)), Place: p)))
            .Where(x => x.Alias.Length > 0)
            .DistinctBy(x => x.Alias)
            .ToArray();

    /// <summary>Every place that kept at least one searchable name (hand-picked + generated).</summary>
    internal static IReadOnlyList<Landmark> All { get; } = Index.Select(x => x.Place).Distinct().ToList();

    /// <summary>The landmark the keyword names (longest alias wins: "KTX khu B" over a shorter alias), or null.</summary>
    public static Landmark? Find(string? keyword)
    {
        var text = TextSearch.Abbreviate(TextSearch.Fold(keyword));
        return Index.Where(x => TextSearch.ContainsTerm(text, x.Alias, wholeWord: true))
            .OrderByDescending(x => x.Alias.Length).Select(x => x.Place).FirstOrDefault();
    }
}
