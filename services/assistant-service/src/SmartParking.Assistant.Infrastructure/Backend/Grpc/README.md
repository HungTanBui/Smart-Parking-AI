# GrpcParkingBackendClient (not built yet – waiting for the Backend to settle the [AI] parts and run the services)

> **Today:** `Backend/Http/HybridParkingBackendClient` (`Backend:Mode = Hybrid`, default) already calls the real Backend over REST
> through the API Gateway for what it serves – **my profile** (`GET /api/user/profile`) and **my vehicles** (`GET /api/user/vehicle/my-vehicles`), the user's JWT forwarded –
> and keeps the mock for the rest. Only the Vehicle service has a running gRPC server, and its RPCs (by id / plate) don't list a
> user's vehicles, so REST is used. Add each new Backend API to the hybrid client as it lands; the steps below are for a later move to gRPC.

1. Take the Backend `.proto` files (`smart-parking-backend/src/Shared/SmartParking.Shared.Grpc/Protos`). The proposal with the parts
   the assistant needs: `contracts/protos/backend/` – the Backend has 5 services (ParkingLot, Booking, Vehicle, Payment, Identity),
   IDs are GUID strings. The model learned integer `lot_id`s → the adapter keeps a GUID ↔ number map (see
   `docs/integration/ai-backend-api.md` section 9).
2. Add the `Grpc.Net.ClientFactory`, `Google.Protobuf`, `Grpc.Tools` packages; declare `<Protobuf Include="..." GrpcServices="Client" />`.
3. Write `GrpcParkingBackendClient : IParkingBackendClient` in this folder – forward the user's JWT in the `authorization`
   metadata, map business errors (`BusinessError`) to `BackendResult.Fail`.
4. Change 1 line in `DependencyInjection.cs`: `IParkingBackendClient` → `GrpcParkingBackendClient`
   (or pick by the `Backend:Mode = Mock | Grpc` setting). Application, tools and prompts need no change.
