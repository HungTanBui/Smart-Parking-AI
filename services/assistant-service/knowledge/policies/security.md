---
docKey: policy.security
topic: security
title: An ninh và nhận diện biển số
version: 1
effectiveFrom: 2026-11-15
lotId:
source: BE 76bd4d4 Session Domain/ValueObjects/EntryBarrierDecision.cs
---

## Nhận diện biển số ở làn vào
Camera ở làn vào đọc biển số xe. Barrier tự mở khi hệ thống đọc biển số với độ tin cậy trên 90%, hoặc khi biển số khớp một lượt đặt chỗ đã xác nhận ở bãi đó.

## Khi barrier không tự mở
Xe đang có một lượt gửi chưa ra thì barrier không tự mở. Các trường hợp còn lại không đủ điều kiện tự mở thì nhân viên bãi kiểm tra và cho vào thủ công.
