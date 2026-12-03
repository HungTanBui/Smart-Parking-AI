---
docKey: policy.cancellation
topic: cancellation
title: Huỷ đặt chỗ và hoàn tiền
version: 1
effectiveFrom: 2026-11-15
lotId:
source: BE da8b6be CancelReservationCommand.cs:81-129; ConflictingReservationDto.cs:26-38
---

## Lượt đặt chưa thanh toán
Huỷ lượt đặt chưa thanh toán thì không mất tiền.

## Lượt đặt đã thanh toán
Huỷ trước giờ bắt đầu hơn 1 giờ: được hoàn 100%.
Huỷ khi còn 1 giờ hoặc ít hơn: vẫn huỷ được nhưng không được hoàn tiền.
Còn dưới 15 phút tới giờ bắt đầu, hoặc đã tới giờ: không huỷ được nữa. Bạn có thể đặt một khung giờ khác.

## Bãi huỷ lượt đặt của bạn
Nếu nhân viên hoặc quản lý bãi huỷ lượt đặt, bạn được hoàn đủ 100%.

## Tiền hoàn về đâu
Tiền hoàn vào ví SPACEIN của bạn. Nếu bạn đã trả bằng tiền mặt thì nhận lại tiền mặt tại quầy.

## Muốn biết số tiền hoàn của một lượt cụ thể
Hãy nhờ Navi kiểm tra lượt đặt đó. Số tiền chính xác do hệ thống tính theo thời điểm bạn huỷ.
