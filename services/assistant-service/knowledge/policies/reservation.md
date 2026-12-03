---
docKey: policy.reservation
topic: reservation
title: Giữ chỗ và đặt chỗ trước
version: 2
effectiveFrom: 2026-11-15
lotId:
source: BE da8b6be CreatePendingReservationCommandValidator.cs:16,19,37-50; CreatePendingReservationCommandHandler.cs:81-108,176; CancelReservationCommand.cs:113; BE b418fac7 ReservationRepository.cs GetActiveConfirmedForPlateAsync
---

## Ai được đặt chỗ
Đặt chỗ trước dành cho tài khoản đã đăng nhập. Biển số dùng để đặt phải nằm trong danh sách xe của chính bạn.

## Thời lượng và thời điểm đặt
Mỗi lượt đặt theo giờ dài tối đa 7 ngày. Muốn gửi lâu hơn thì chọn vé tháng. Bạn đặt trước tối đa 30 ngày.

## Giữ chỗ chờ thanh toán
Sau khi bấm đặt, ô được giữ 15 phút để bạn thanh toán. Quá 15 phút chưa thanh toán thì lượt đặt tự hết hạn và ô được nhả cho người khác.

## Giới hạn để tránh giữ chỗ trùng
Mỗi tài khoản chỉ có một lượt đang chờ thanh toán tại một thời điểm. Một xe không giữ được hai lượt đặt trùng giờ, kể cả ở ô khác hay bãi khác; muốn đổi thì huỷ lượt cũ trước. Xe đang đỗ trong bãi thì không đặt được lượt mới bắt đầu trong vòng 15 phút tới.

## Vào bãi
Khi xe vào, hệ thống khớp với lượt đặt sớm nhất 15 phút trước giờ bắt đầu.

## Đến trễ bao lâu thì mất chỗ đã đặt?
Nếu lượt đặt đã được xác nhận, bạn vẫn có thể dùng lượt đó khi đến trễ, miễn là đến đúng bãi, dùng đúng biển số và chưa qua giờ kết thúc ghi trên đơn. Sau giờ kết thúc, lượt đặt đã hết giờ. Mốc 15 phút giữ chỗ chờ thanh toán áp dụng khi lượt đặt chưa thanh toán.
