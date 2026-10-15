namespace SmartParking.Assistant.Application.Tools.ParkingLots;

/// <summary>
/// Well-known places users name instead of a district ("gần KTX khu B", "gần chợ Bến Thành") → coordinates, so
/// get_parking_lots can search around them. Offline on purpose: the demo never depends on a geocoding API.
/// shortcut: hand-made list (coordinates to ~200 m, around the mock-data areas); add a geocoding fallback once the deploy has an API key.
/// </summary>
public static class Landmarks
{
    public sealed record Landmark(string Name, GeoPoint Point, string[] Aliases);

    private static Landmark L(string name, double lat, double lng, params string[] aliases) => new(name, new GeoPoint(lat, lng), [name, .. aliases]);

    private static readonly Landmark[] All =
    [
        // TP.HCM
        L("KTX khu A ĐHQG-HCM", 10.8782, 106.8062, "ký túc xá khu A", "KTX khu A"),
        L("KTX khu B ĐHQG-HCM", 10.8823, 106.7826, "ký túc xá khu B", "KTX khu B"),
        L("Làng Đại học Quốc gia TP.HCM", 10.8700, 106.8030, "làng đại học", "ĐHQG-HCM", "ĐHQG TP.HCM", "đại học quốc gia TP.HCM"),
        L("Trường Đại học FPT TP.HCM", 10.8411, 106.8099, "ĐH FPT TP.HCM", "FPT University HCM"),
        L("Khu Công nghệ cao TP.HCM", 10.8450, 106.7950, "khu công nghệ cao", "khu CNC", "SHTP"),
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
        // Hà Nội
        L("Hồ Hoàn Kiếm", 21.0288, 105.8525, "Hồ Gươm", "hồ Hoàn Kiếm"),
        L("Lăng Chủ tịch Hồ Chí Minh", 21.0368, 105.8346, "Lăng Bác", "quảng trường Ba Đình"),
        L("Văn Miếu – Quốc Tử Giám", 21.0277, 105.8355, "Văn Miếu"),
        L("Bệnh viện Bạch Mai", 21.0013, 105.8410, "Bạch Mai", "BV Bạch Mai"),
        L("Sân bay Nội Bài", 21.2187, 105.8042, "Nội Bài"),
        L("Trường Đại học FPT Hà Nội", 21.0124, 105.5253, "ĐH FPT Hòa Lạc", "ĐH FPT Hà Nội"),
        // Đà Nẵng
        L("Cầu Rồng", 16.0612, 108.2272),
        L("Chợ Hàn", 16.0681, 108.2244),
        L("Biển Mỹ Khê", 16.0610, 108.2470, "Mỹ Khê"),
        L("Sân bay Đà Nẵng", 16.0439, 108.1994),
        L("Đại học FPT Đà Nẵng", 15.9689, 108.2609, "ĐH FPT Đà Nẵng", "FPT City"),
        // Cần Thơ
        L("Bến Ninh Kiều", 10.0337, 105.7878),
        L("Trường Đại học Cần Thơ", 10.0299, 105.7706, "ĐH Cần Thơ"),
        L("Đại học FPT Cần Thơ", 10.0125, 105.7324, "ĐH FPT Cần Thơ"),
        // Quy Nhơn
        L("Đại học FPT Quy Nhơn", 13.8039, 109.2191, "ĐH FPT Quy Nhơn"),
    ];

    private static readonly (string Alias, Landmark Place)[] Index =
        All.SelectMany(p => p.Aliases.Select(a => (TextSearch.Abbreviate(TextSearch.Fold(a)), p))).ToArray();

    /// <summary>The landmark the keyword names (longest alias wins: "KTX khu B" over a shorter alias), or null.</summary>
    public static Landmark? Find(string? keyword)
    {
        var text = TextSearch.Abbreviate(TextSearch.Fold(keyword));
        return Index.Where(x => TextSearch.ContainsTerm(text, x.Alias, wholeWord: true))
            .OrderByDescending(x => x.Alias.Length).Select(x => x.Place).FirstOrDefault();
    }
}
