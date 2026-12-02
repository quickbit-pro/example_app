import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/features/wallets/domain/exchange_idempotency.dart';

void main() {
  Map<String, Object?> payload({double amount = 10, String budget = 'b1'}) => {
        'sourceBudgetId': budget,
        'fiatCurrency': 'EUR',
        'fiatAmount': amount,
        'cryptoCurrency': 'USDC',
        'chainId': 1,
        'destinationAddress': '0xabc',
      };

  late int counter;
  ExchangeIdempotency build() {
    counter = 0;
    return ExchangeIdempotency(generate: () => 'key-${++counter}');
  }

  test('an identical retry keeps the key', () {
    final keys = build();
    expect(keys.keyFor(payload()), 'key-1');
    expect(keys.keyFor(payload()), 'key-1');
  });

  test('a changed amount, budget or field gets a new key', () {
    final keys = build();
    expect(keys.keyFor(payload()), 'key-1');
    expect(keys.keyFor(payload(amount: 11)), 'key-2');
    expect(keys.keyFor(payload(amount: 11, budget: 'b2')), 'key-3');
    expect(keys.keyFor({...payload(amount: 11, budget: 'b2'), 'chainId': 56}),
        'key-4');
  });

  test('editing back to a previous payload does not resurrect an old key', () {
    final keys = build();
    keys.keyFor(payload());
    keys.keyFor(payload(amount: 11));
    expect(keys.keyFor(payload()), 'key-3');
  });

  test('renew forces a new key for the same payload', () {
    final keys = build();
    expect(keys.keyFor(payload()), 'key-1');
    keys.renew();
    expect(keys.keyFor(payload()), 'key-2');
  });
}
