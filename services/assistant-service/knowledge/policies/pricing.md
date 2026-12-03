---
docKey: policy.pricing
topic: pricing
title: Cách tính phí đỗ xe
version: 1
effectiveFrom: 2026-11-15
lotId:
source: BE 76bd4d4 Booking ReservationFeeCalculator.cs; Parking LotPricingPolicy.cs:5-17; Parking PricingTerms.cs:8-10,57; Booking ParkingSlotGateway.cs:216; GetFeeEstimateQueryHandler.cs:38
---

## Nguyên tắc chung
Phí tính theo thời gian đỗ, làm tròn lên theo block phút của từng bãi. Mỗi bãi có bảng giá riêng: giá block đầu, giá mỗi giờ tiếp theo, và giá theo block dài cho lượt gửi quá 24 giờ.

## Giá áp dụng cho lượt của bạn
Bảng giá có thể thay đổi theo thời gian. Lượt đặt hoặc lượt gửi giữ mức giá đang hiệu lực lúc bắt đầu.

## Giờ cao điểm và lúc bãi gần đầy
Bãi có thể áp hệ số tăng giá trong khung giờ cao điểm hoặc khi bãi gần đầy. Nếu cả hai cùng xảy ra thì chỉ lấy hệ số cao hơn. Giá sau khi tăng không vượt quá 150% giá gốc.

Hệ số tăng giá được chốt lúc xe vào bãi. Ô bạn đã đặt trước không bị tăng giá giờ cao điểm hay lúc bãi gần đầy.

## Con số cụ thể
Giá từng bãi và số tiền ước tính cho thời gian bạn định gửi, hãy hỏi Navi tra bảng giá hoặc ước tính phí cho bãi đó.
