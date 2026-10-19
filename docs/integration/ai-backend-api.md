# AI assistant → Backend API – designed from the Product Backlog

Source: `Product_Backlog.xlsx` (8 epics, 36 user stories) matched against the assistant's current tools
(`services/assistant-service/src/SmartParking.Assistant.Application/Tools`). Since 11/10/2026 the proposals are written straight into
**the Backend's protos** (5 services, see section 9): [`contracts/protos/backend/`](../../contracts/protos/backend/). RPC names
in sections 2–3 are business names; the real proto names are in the table in section 9.2.

In short:
- The assistant **already covers** the customer-facing core: lot search, prices, fee estimates, policies, my vehicles/sessions/reservations,
  reservation and cancellation drafts, directions, hand-over to staff.
- **The Backend needs to add 4 things** (section 3): lot filtering/sorting/paging, free spots per floor/zone, monthly passes, outstanding debt.
  All are **read** APIs; the assistant gains no new write rights.
- **Not** in the assistant: OTP/MFA/eKYC, payments, any Admin/Staff features (section 2.3).

## 1. Principles (unchanged)

| Principle | Why |
|---|---|
| The Backend is the **only** place making business decisions (fees, spot checks, vehicle ownership). The assistant only reads and forwards. | The model can be wrong; figures must come from the Backend. |
| Every write takes **2 steps**: `Validate…/Preview…` (no write) → the user taps **Confirm** in the UI → `Create…/Cancel…`. The model never calls step 2 itself. | SRS 6.4; prevents the model reserving/cancelling by mistake. |
| Personal-data RPCs **take no `user_id`**; the assistant forwards the user's JWT in metadata and the Backend derives the user. | Blocks prompt injection like "show me user003's cars". |
| Business errors come back in `BusinessError {code, Vietnamese message}`, not as exceptions. | The model can read them to explain and self-correct (e.g. `LOT_FULL` → suggest another lot). |
| **Don't add a tool if an existing one can be enriched.** | Self-hosted 7B model: each tool adds ~250 prompt tokens (≈ +15 s on CPU) and needs new fine-tune data. |

## 2. User story by user story

**Assistant** column symbols: 💬 answers (reads data) · 📝 drafts, the user confirms · ↗ hands over to an FE screen
(action) · ⛔ out of the assistant's scope.
**API** column: ✅ in the draft proto · ➕ needs adding (section 3) · — not needed.

### 2.1 Customers / walk-ins – the assistant takes part

| ID | What the assistant does | Tool | Backend RPC | API |
|---|---|---|---|---|
| US-1.4 Vehicle management | 💬 "which cars are on my account". Add/edit/delete a car ↗ vehicle screen (needs plate validation, 10-car limit). | `get_my_vehicles` | `ListMyVehicles` | ✅ |
| US-2.2 2D/3D map | ↗ action `show_lot_map` opens the lot map when the user asks "show me the lot layout". | (action) | — | — |
| US-2.3 Real-time spot status | 💬 "which floor of lot X has space", "how many spots are left". `available_spots` = **Free** spots (not Maintenance/Reserved). | `get_parking_lots(lot_id)` also returns per floor/zone | `GetLotAvailability` | ➕ |
| US-3.1 Nearest lot | 💬 default radius 5 km, up to 10 km when the user agrees. | `search_nearby_parking_lots` | `SearchNearbyLots` | ✅ |
| US-3.2 Filter & sort | 💬 "cheapest", "open now", "nearest in District 1". Filtering is currently done by the assistant over the whole list → won't scale to thousands of lots. | both lot-search tools + `sort_by`, `open_now` parameters | `SearchNearbyLots`, `ListParkingLots` with filter/sort/page | ➕ |
| US-3.3 Directions | 💬 travel time/distance; ↗ `start_navigation` opens Google Maps. | `get_directions`, `start_navigation` | (Google Maps/OSRM, not via the Backend) | — |
| US-3.4 Voice Assistant | This is the assistant (browser STT → LLM → TTS). | — | — | — |
| US-3.5 Full lot | 💬 no draft; `ValidateReservation` returns `LOT_FULL` → suggest another nearby lot. | `prepare_reservation` | `ValidateReservation` | ✅ |
| US-4.1 15-minute hold | 📝 after confirmation the reservation is `PendingPayment`; the assistant states the `hold_expires_at` deadline and ↗ action `open_payment`. | `prepare_reservation` | `CreateReservation` | ✅ (+ new action) |
| US-4.2 Concurrency conflict | The assistant sends `idempotency_key` = draft id; the Backend returns `SLOT_TAKEN` if someone just took it → the assistant apologises and offers to choose again. | — | `CreateReservation` | ✅ (+ error code) |
| US-4.3 Cancellation & refund | 📝 preview the refund % (100% if cancelled over 1 hour before), then the user confirms. | `prepare_cancellation` | `PreviewCancellation`, `CancelReservation` | ✅ |
| US-4.4 Monthly pass | 💬 the lot's random/fixed plan prices, availability, when my pass expires. Sign-up ↗ `open_subscription_form` (needs eKYC approval – the assistant collects no documents). | `get_parking_lots(lot_id)` (the lot's plans) + `get_my_account` (my passes) | `ParkingLot.monthly_plans`, `ListMySubscriptions` | ➕ |
| US-4.5 30% monthly pass cap | 💬 indirectly: "this lot is out of monthly passes" via `monthly_plans[].remaining`. | as above | as above | ➕ |
| US-5.1/5.2 ANPR, check-in | 💬 "has my car entered / which spot" (the session check-in created); ↗ `show_checkin_qr` when the user needs the entry QR code. | `find_my_car` | `ListMyActiveSessions` | ✅ |
| US-5.5 Walk-in customers | 💬 "how much is my ticket now" **only when the user gives the ticket code** (a plate isn't enough – anyone can read someone else's plate). | (P2) `get_guest_ticket` | `GetGuestTicket(ticket_code)` | ➕ P2 |
| US-6.1 Block & overnight fees | 💬 fee estimate, explained line by line (`breakdown`). | `estimate_parking_fee` | `EstimateFee` | ✅ |
| US-6.2 Payment | ↗ `open_payment`. The assistant **never** collects card/wallet details or calls the payment gateway. | (action) | — | — |
| US-6.3 "Pending" debt | 💬 "do I still owe fees", explains why reservations are locked. | `get_my_account` | `ListMyOutstandingPayments` | ➕ |
| US-6.4 Receipts | 💬 (P2) "send me yesterday's receipt again" → ↗ receipt link. | (P2) | `ListMyReceipts` | ➕ P2 |
| US-7.2 Time-up reminder | 💬 "how long has my car been parked, how much so far" from the session (`estimated_fee_vnd`). Sending notifications is the Backend's job. | `find_my_car` | `ListMyActiveSessions` | ✅ |
| General policies | 💬 holds, cancellation, fees, free time, overnight, payment, monthly passes, security, personal data. | `get_parking_policies` | `ListPolicies` | ✅ (content to be settled, section 5) |
| Complaints, exceptions | 💬 hand over to staff (hotline/email). | `escalate_to_human` | — | — |

### 2.2 Indirect impact

| ID | Effect on the assistant |
|---|---|
| US-2.1 Lot/Zone/Floor | `slot_code`, `floor` in sessions/reservations must follow the new structure so the assistant can say "Floor 2 – Zone B – spot B-12". |
| US-2.4 Manual override | Maintenance spots don't count in `available_spots`. |
| US-5.4 Wrong-spot parking | If the Backend reassigns the spot automatically, `ListMyActiveSessions` must return the **new** spot. |
| US-8.5 Audit log | Create/Cancel from the assistant carry `source = "assistant"` so logs tell them apart from app actions. |

### 2.3 Out of the assistant's scope (on purpose)

| ID | Why |
|---|---|
| US-1.1 Sign-up/OTP, US-1.2 Sign-in/MFA | OTP codes/passwords never pass through the LLM. The assistant only points to the sign-in screen. |
| US-1.3 eKYC (ID card/driving licence) | Sensitive data under Decree 13/2023 – never in the LLM's prompt/logs. |
| US-2.1, US-2.4, US-5.3, US-7.3, US-8.1–8.4 (Admin/Staff) | The assistant serves customers; a customer JWT has no such rights. An assistant for Staff/Admin (revenue, heatmaps) is a separate product needing its own permissions – not in this version. |
| US-4.2, US-5.1, US-5.2, US-6.2 (system parts) | Run entirely in the Backend/vision-service. |
| US-7.1, US-7.3 Notifications | Sent by the Backend itself. |

## 3. Proposed additions for the Backend (already in the draft protos)

Prioritised by the backlog's priority column. All are **reads**; no new write RPCs.

| # | Change | Why | User story | Priority |
|---|---|---|---|---|
| B1 | `SearchNearbyLotsRequest` and `ListParkingLotsRequest` gain `keyword`, `open_now`, `max_hourly_rate_vnd`, `vehicle_type`, `sort_by` (DISTANCE/PRICE/RATING), `page_size`. `ListParkingLots` returns `total_count`. | Today `ListParkingLots` returns **every** lot and the assistant filters itself → unusable at real scale; "cheapest in District 1" is wrong when the list is cut to the first 10. | US-3.1, US-3.2 | P1 |
| B2 | `GetLotAvailability(lot_id)` → Free/Occupied/Maintenance/Reserved counts per floor/zone, with `updated_at`. | "Which floor has space" + a clear definition of `available_spots`. | US-2.1, US-2.3 | P1 |
| B3 | `ParkingLot.monthly_plans[]` (RANDOM/RESERVED_24_7 type, price, remaining quota) + `ListMySubscriptions`. | Monthly pass prices and expiry questions. | US-4.4, US-4.5 | P1 |
| B4 | `ListMyOutstandingPayments` (Pending debts, reason, whether reservations are locked). | Explains why `ValidateReservation` is refused (`ACCOUNT_LOCKED_UNPAID`). | US-6.3 | P1 |
| B5 | New error codes: `SLOT_TAKEN`, `ACCOUNT_LOCKED_UNPAID`, `KYC_REQUIRED`, `SUBSCRIPTION_QUOTA_FULL`. `CreateReservationRequest`/`CancelReservationRequest` gain `source`. | US-4.2, US-6.3, US-4.4, US-8.5. | several | P0 (just enums/fields) |
| B6 | `GetGuestTicket(ticket_code)` – returns only the running fee and entry time, no vehicle details. | Walk-in customers asking about fees. | US-5.5 | P2 |
| B7 | `ListMyReceipts` (HTML receipt link). | Receipts. | US-6.4 | P2 |

## 4. Changes on the assistant side

| Change | Notes | New fine-tune data needed? |
|---|---|---|
| `search_nearby_parking_lots`, `get_parking_lots`: add `sort_by` (`distance` \| `price` \| `rating`), `open_now`. With B1, push filters down to the Backend; until then filter in the assistant. | Fixes the "cheapest/open now" misses without a new tool. | Yes (round 5) |
| `get_parking_lots(lot_id)` also returns `floors[]` (B2) and `monthly_plans[]` (B3). | No new tool. | Little (replies only) |
| New tool `get_my_account`: my monthly passes (B3) + debt (B4). | The only new tool → 13 tools. | Yes |
| New FE actions: `open_payment`, `show_lot_map`, `open_subscription_form`, `show_checkin_qr`, `open_vehicle_form`. | The server builds URLs/routes, never the model. The FE team must render them – agree first. | No |
| Handle the B5 error codes in the prompt (e.g. `SLOT_TAKEN` → apologise + suggest another lot). | | Little |
| Update the mock Backend to the new protos so it's testable before the Backend is done. | Same approach as today (`MockParkingBackendClient`). | — |

Suggested order: B5 (cheap, catches errors early) → B1 + `sort_by` → B2 → B3/B4 + `get_my_account` → B6/B7.

**Mock status (11/10/2026).** Already in the mock and usable by the assistant right away, since they only add data to existing tool results
(model v3 learns nothing new):

- B2: `get_parking_lots(lot_id)` returns `floors[]` (only for a single lot, so multi-lot lists don't lengthen the prompt).
- B3: the lot's `monthly_plans[]` (random spot / fixed 24/7, price, remaining quota ≤ 30% of spots). Mock prices are simulated.
- B5: `ACCOUNT_LOCKED_UNPAID` while in debt (mock: user003 owes 45.000đ).

Waiting for the next fine-tune round because they need parameters/tools the model hasn't learned: B1 (`sort_by`, `open_now`), `ListMySubscriptions`,
B4 + `get_my_account`, B6, B7.

## 5. Policies to settle with the PO (the mock differs from the backlog)

`ListPolicies` is the only source the assistant uses for policy answers – wrong content means wrong answers.

| Topic | Backlog | Current mock | To do |
|---|---|---|---|
| Free 15 minutes | US-6.1 "first 15 minutes free" | "15 minutes **per day**, once a day" (per SRS 3.5) | PO decides: per visit or per day. |
| Early check-in | US-5.2 "checking in 15 minutes early is free" | ✅ added to `reservation` (11/10) | — |
| Monthly pass | US-4.4 random / fixed 24/7 plans, eKYC required, 30% cap | ✅ content updated; the topic key is still `monthly_fee` because model v3 learned that name | The Backend may name it differently; the adapter maps it. |
| Payment | US-6.2 MoMo, VNPay, ZaloPay, ETC card (PayOS) | ✅ follows the backlog (QR/cash removed) | PO confirms whether cash at the counter is accepted. |
| Debt & account lock | US-6.3 | ✅ added to `payment` | — |
| Overstay penalty | US-7.2 "overstay penalty" | ✅ mentioned in `pricing`, **no penalty amount yet** | PO sets the penalty. |

## 6. Open questions for the Backend team

1. Will the Backend settle on gRPC (per the draft protos) or REST? The assistant only swaps 1 adapter, but needs to know early to keep the mock in line.
2. Which states does `available_spots` count today? (proposal: Free only).
3. Is a reservation tied to a specific spot when held or at check-in? (affects the `slot_code` the assistant reads to the user).
4. Walk-in JWT: is there an anonymous token, or does the assistant call the Backend without a token for public RPCs?

## 7. Distance and directions: what the assistant needs from the Backend

Saying "how far / how long" needs **two coordinates**. A text address can't be measured.

| Coordinate | Source | Required? |
|---|---|---|
| User position | Sent by the device with each question (browser/app GPS) – not via the Backend | Without it the assistant **doesn't state distances**, only shows a directions button (Google Maps finds the position itself) |
| Lot position | The lot's `latitude`, `longitude` – **the Backend's real proto lacks them** (proposed fields 7–8 in `parking_lot.proto`) | **Yes.** The admin picks the point on a map when creating the lot (US-2.1), the Backend stores it once |

- **Great-circle distance** (`distance_km` in lot search results): the assistant computes it from the two coordinates (Haversine), no external service.
- **Real route + travel time** (`get_directions`): Google Maps Directions via SerpApi, traffic-aware.
- The server stops the model from making things up: asked "how far / how long" without the model calling `get_directions`, the server calls it for the right lot before answering (eval r098).
- If the Backend stores only addresses: they must be geocoded (address → coordinates). Do it **once in the Backend when a lot is created/edited**, not by the assistant per question (slow, uses quota, VN addresses often geocode off).

## 8. Vision → Backend → assistant

The two AI services **never call each other**: vision sends results to the Backend, the Backend stores them, the assistant reads them from the Backend.

| # | Vision data | Backend stores / returns | Assistant uses | Status |
|---|---|---|---|---|
| V1 | `spots/analyze` → `SpotOut{spotId, plate, status}` | `camera = SpotObservation{slot_number, status, observed_at}` in reservations/sessions (`booking.proto`) | `find_my_car` returns the spot the camera sees the car in + a wrong-spot warning (`WrongVehicle`/`Unexpected`/`WrongType`) | ✅ assistant + mock + proto (11/10) |
| V2 | `plates/recognize` → `autoAccepted = false` (plate < 90 %) | The latest gate event for the user's car: plate read, whether the barrier opened, why | "Why didn't the barrier open?" → explain it awaits staff confirmation / there's no reservation | Proposed – needs a new RPC + fine-tune data |
| V3 | `bodyType` | Stored per session | Checked against the registered vehicle (`get_my_vehicles`) | Proposed |

Shared conventions already agreed: both sides display plates as `51F-888.38` and normalise the same way for matching (strip
non-alphanumerics, uppercase). A wrong-spot warning becomes a violation only after staff confirm it (`security` policy).

## 9. Matching against the real Backend (repo `smart-parking-backend`, branch `feature/identity-service`, 11/10/2026)

### 9.1 What the Backend has

| Part | Status |
|---|---|
| Identity service (REST) | ✅ Running: sign-up + email verification, sign-in, refresh token, sign-out, forgot/reset password, profile, change password. One login session enforced with Redis. Roles: 1 Admin, 2 Manager, 3 Staff, 4 User |
| API Gateway (YARP) | ✅ Running, only routes `/api/auth`, `/api/user`, `/api/identity` → Identity |
| Internal gRPC | 📝 5 proto files (ParkingLot, Booking, Vehicle, Payment, Identity), **no service implemented** – including `IdentityGrpcService` (commented out in `Program.cs`) |
| ParkingLot, Booking, Vehicle, Payment | ⏳ No code yet |
| `develop` / `main` | Still "Initial commit" |

### 9.2 Assistant tools → Backend RPCs

The "Exists?" column compares with the Backend's original protos. The full proposal: [`contracts/protos/backend/`](../../contracts/protos/backend/)
(every original field/rpc kept, additions only – checked automatically and compiled with Grpc.Tools).

| Assistant tool | Service.RPC | Exists? |
|---|---|---|
| `search_nearby_parking_lots` | `ParkingLotGrpc.SearchNearbyParkingLots` | ➕ new |
| `get_parking_lots` (by area/name) | `ParkingLotGrpc.ListParkingLots` | ➕ new |
| `get_parking_lots` (by ID) | `ParkingLotGrpc.GetParkingLotById` | ✅ exists, **missing coordinates, prices, opening hours, amenities, floors, monthly passes** (fields 7–19 added) |
| `estimate_parking_fee` | `ParkingLotGrpc.EstimateFee` | ➕ new |
| `get_parking_policies` | `ParkingLotGrpc.ListPolicies` | ➕ new (or a separate PolicyGrpc – the Backend's choice) |
| `get_my_vehicles` | `VehicleGrpc.ListVehiclesByOwner` | ➕ new |
| `get_my_reservations`, `find_my_car` | `BookingGrpc.ListBookingsByUser` | ➕ new (`GetActiveBookingByUser` returns only 1 booking) |
| `prepare_reservation` → draft | `BookingGrpc.ValidateBooking` | ➕ new, no write |
| The user confirms a reservation | `BookingGrpc.CreateBooking` | ➕ new |
| `prepare_cancellation` → draft | `BookingGrpc.PreviewCancellation` | ➕ new, no write |
| The user confirms a cancellation | `BookingGrpc.CancelBooking` | ➕ new |
| Debt (B4), receipts (B7) | `PaymentGrpc.ListOutstandingPaymentsByUser`, `ListReceiptsByUser` | ➕ new |
| Check the login session is still valid | `IdentityGrpc.ValidateToken` | ✅ in the proto, **service not enabled** |
| `get_directions`, `start_navigation` | (Google Maps, not via the Backend) – needs lot coordinates | — |
| `escalate_to_human` | (no Backend call) | — |

### 9.3 Conventions to agree on

| Issue | What the Backend does | Proposal |
|---|---|---|
| IDs | GUID strings | **Keep GUIDs.** The model learned integer `lot_id`s ("Bãi #28"), so the assistant's adapter keeps an in-memory GUID ↔ number map. Nothing changes in the Backend. |
| Times | `string` (format unspecified) | ISO 8601 **with offset**: `2026-10-12T08:00:00+07:00` |
| Money | `double fee`, `double amount` | `int64 ..._vnd` (integer VND). `double` rounds wrong when summed |
| Business errors | `bool success` + `string message` | Add a fixed `error_code` (list in `booking.proto`) so the assistant handles each case right; `message` in user-readable Vietnamese |
| Who the user is | — | `user_id` always comes from the JWT on the assistant side, never from the chat |
| Writes | — | `CreateBooking` / `CancelBooking` carry `source = "assistant"` (audit, US-8.5) and an `idempotency_key` |

### 9.4 Sign-in (JWT)

- Identity signs tokens with **HS256** using a shared key (`JwtSettings:Secret`), issuer `SmartParking.Identity`, audience
  `SmartParking.Clients`, `sub` = the user's Guid. The assistant **supports it** since 11/10: set `Jwt__SigningKey` (environment
  variable) to that same key; the default issuer/audience already match.
- A logged-out token keeps a valid signature until it expires (24 hours), because only Identity knows the session was revoked (Redis). The Gateway
  also only checks signatures. Proposal: enable `IdentityGrpcService.ValidateToken` so the assistant (and other services) can check sessions.
- Longer term, move to **RS256**: Identity keeps the private key, other services need only the public key, and nobody else can sign
  tokens. The assistant already supports it (`Jwt__PublicKeyPem`).

### 9.5 Gateway

Add a route for the assistant so the Frontend calls a single address (snippet for `ReverseProxy` in the Gateway's `appsettings.json`):

```json
"assistant-route": { "ClusterId": "assistant-cluster", "Match": { "Path": "/api/assistant/{**catch-all}" } }
"assistant-cluster": { "Destinations": { "assistant": { "Address": "http://localhost:5006" } } }
```

Chat allows guests, so this route has **no** `AuthorizationPolicy`; the assistant checks the token itself when present.

### 9.6 Issues found on the Backend side (reported to the Backend team; the assistant never edits the Backend repo)

| Severity | Issue | Proposal |
|---|---|---|
| High | The JWT signing key sits in the Gateway's `appsettings.json` and as the default value in `Program.cs`; the repo is on a shared GitLab | Read it from environment variables / secrets, drop the default, **rotate the key** since the old one is exposed in git history |
| Medium | The Gateway allows CORS `AllowAnyOrigin` | Allow only the Frontend domain |
| Medium | The Gateway doesn't check login sessions (section 9.4) | Check via Identity or let each service check |
| Low | Identity REST uses port 5001, clashing with vision-service on one machine | Change one of them (e.g. vision 5002) |
