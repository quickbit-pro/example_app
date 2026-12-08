import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/core/formatters/transaction_display.dart';
import 'package:mobile_flutter/features/wallets/domain/exchange_models.dart';

void main() {
  test('platform text never shows the card provider or exchange by their own names', () {
    expect(
        exchangeProviderDisplayText(
            'The Interlace withdrawal outcome requires review. Contact support before submitting another withdrawal.'),
        'The crypto card withdrawal outcome requires review. Contact support before submitting another withdrawal.');
    expect(
        exchangeProviderDisplayText(
            'Balance is available, but the matching BoomFi deposit movement is not confirmed yet.'),
        'Balance is available, but the matching ZBX deposit movement is not confirmed yet.');
    expect(
        exchangeProviderDisplayText(
            'Quote declined. Choose whether to keep the crypto on BoomFi or return it to Interlace.'),
        'Quote declined. Choose whether to keep the crypto on ZBX or return it to your crypto card.');
    expect(exchangeProviderDisplayText('Interlace'), 'Crypto card');
    expect(exchangeProviderDisplayText('interlace_to_equals'), 'interlace_to_equals');
    expect(
        transactionDisplayTitle('Interlace withdrawal to Equals Money'),
        'Transfer to fiat account');
    expect(
        BoomFiTransfer.fromJson({
          'CompletionMessage':
              'Interlace withdrawal submission is pending confirmation.'
        }).completionMessage,
        'Crypto card withdrawal submission is pending confirmation.');
  });
}
