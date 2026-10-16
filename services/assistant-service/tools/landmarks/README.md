# Landmark directory (quick lookup of well-known places)

Users often name a place instead of a district: "bãi gần KTX khu B", "gần F-Town 1", "gửi xe gần hồ Hoàn Kiếm".
`Landmarks.Find()` (Application, `Tools/ParkingLots/Landmarks.cs`) turns that name into coordinates, and
`get_parking_lots` returns the lots within 5 km of it – offline, no geocoding API.

The directory has two parts:

| Part | Where | Size | Notes |
|---|---|---|---|
| Hand-picked | `Landmarks.cs` (`HandPicked`) | ~36 | Checked by hand; **wins** on a name clash. Add here what users ask for but the generator misses (e.g. F-Town 1/2/3 are plain buildings in OSM) |
| Generated | `Tools/ParkingLots/Data/Landmarks.json` (embedded resource) | 5,000 (~480 KB) | Built by `build_landmarks.py` from OpenStreetMap |

## Rebuilding the generated part

```powershell
cd services/assistant-service/tools/landmarks
python -m venv .venv
.venv/Scripts/python -m pip install osmium
curl -L -o .cache/vietnam-latest.osm.pbf https://download.geofabrik.de/asia/vietnam-latest.osm.pbf   # ~330 MB
.venv/Scripts/python build_landmarks.py                     # ~5–7 min; default 5,000 places (team rule: no big files in git); --total N, --pbf <file>, --find "name1,name2" (debug)
```

Then run the unit tests (`LandmarksTests`, `ToolCallRepairTests`, `ExtendedToolsTests`) and commit `Landmarks.json`.
`.cache/` and `.venv/` are git-ignored.

## What gets in

- Only named places inside the 5 cities that have parking data (TP.HCM, Hà Nội, Đà Nẵng, Cần Thơ, Quy Nhơn),
  city quotas 45 / 35 / 10 / 5 / 5 % (unused quota goes to the best remaining places).
- Ranked by how well-known a place is: `wikidata`/`wikipedia` (+100), then kind – airport, university > hospital,
  mall, attraction > market, stadium, historic > school > company > supermarket > hotel > restaurant > cafe > shop.
- Restaurants, cafes, shops, banks, plain buildings and lakes only with a sign of being known
  (wikidata, website, English name or brand).
- Names that only say what a place is ("Trường Tiểu học", "Chợ", "Quán cơm") are dropped.
- A name used by more than one place (chain branches such as Highlands Coffee or Circle K, schools with the same name in
  several districts) is kept only as **"<name> <street>"** ("Highlands Coffee Đường Ngô Quyền"); a bare "Highlands Coffee"
  stays unknown on purpose, so the assistant asks which branch instead of guessing. Branches without `addr:street` are dropped.

## Licence

Data © OpenStreetMap contributors, available under the Open Database License (ODbL 1.0) – https://www.openstreetmap.org/copyright.
The attribution is kept in `Landmarks.json` (`source`) and in `README-AI.md`.
