# GrpcParkingBackendClient (chưa làm – chờ Backend công bố .proto)

1. Lấy bản `.proto` chính thức của Backend (bản nháp đề xuất: `contracts/protos/parking-backend.proto`).
2. Thêm package `Grpc.Net.ClientFactory`, `Google.Protobuf`, `Grpc.Tools`; khai báo `<Protobuf Include="..." GrpcServices="Client" />`.
3. Viết `GrpcParkingBackendClient : IParkingBackendClient` trong thư mục này – chuyển tiếp JWT của người dùng qua metadata
   `authorization`, map lỗi nghiệp vụ (`BusinessError`) sang `BackendResult.Fail`.
4. Đổi 1 dòng trong `DependencyInjection.cs`: `IParkingBackendClient` → `GrpcParkingBackendClient`
   (hoặc chọn theo cấu hình `Backend:Mode = Mock | Grpc`). Application, tool và prompt không phải sửa gì.
