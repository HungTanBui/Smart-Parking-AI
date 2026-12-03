---
docKey: policy.payment
topic: payment
title: Thanh toán
version: 1
effectiveFrom: 2026-11-15
lotId:
source: BE da8b6be Payment Domain/Enums/PaymentMethod.cs; PaymentsController.cs:179-198; CreateDebtPaymentUrlCommandValidator.cs:42-43; PaymentTransaction.cs:274
---

## Cách thanh toán
SPACEIN nhận thanh toán qua VNPay, PayOS (quét mã VietQR), ví SPACEIN và tiền mặt tại quầy.

## Link thanh toán
Link thanh toán trực tuyến hết hạn sau 15 phút. Hết hạn thì tạo link mới.

## Khoản phí còn nợ
Nếu lượt gửi xe còn phí chưa thanh toán, bạn trả khoản nợ đó qua VNPay hoặc PayOS.
