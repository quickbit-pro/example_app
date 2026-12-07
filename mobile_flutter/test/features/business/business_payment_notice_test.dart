import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/features/business/application/business_providers.dart';
import 'package:mobile_flutter/features/business/presentation/business_payment_notice.dart';

Future<int> _pump(
  WidgetTester tester, {
  required String state,
  bool isBusinessAccount = true,
}) async {
  var calls = 0;
  await tester.pumpWidget(ProviderScope(
    overrides: [
      businessWorkflowProvider.overrideWith((ref) async {
        calls++;
        return {'state': state};
      }),
    ],
    child: MaterialApp(
      home: Scaffold(
        body: BusinessPaymentNotice(isBusinessAccount: isBusinessAccount),
      ),
    ),
  ));
  await tester.pumpAndSettle();
  return calls;
}

void main() {
  test('only unpaid opening fee states count as payment due', () {
    expect(businessPaymentDue('PAYMENT_REQUIRED'), isTrue);
    expect(businessPaymentDue('DIFFERENCE_REQUIRED'), isTrue);
    for (final state in [null, 'SELECT_TIER', 'DRAFT', 'SUBMITTED', 'unknown']) {
      expect(businessPaymentDue(state), isFalse, reason: '$state');
    }
  });

  testWidgets('an unpaid opening fee is shown on Home', (tester) async {
    await _pump(tester, state: 'PAYMENT_REQUIRED');

    expect(find.text('Complete the opening payment to continue.'), findsOneWidget);
    expect(find.text('Pay securely with Stripe'), findsOneWidget);
  });

  testWidgets('an unpaid balance is shown on Home', (tester) async {
    await _pump(tester, state: 'DIFFERENCE_REQUIRED');

    expect(find.text('The remaining opening fee is due.'), findsOneWidget);
  });

  testWidgets('nothing is shown once the fee is settled', (tester) async {
    await _pump(tester, state: 'DRAFT');

    expect(find.byType(Card), findsNothing);
  });

  testWidgets('personal accounts never query the business workflow',
      (tester) async {
    final calls =
        await _pump(tester, state: 'PAYMENT_REQUIRED', isBusinessAccount: false);

    expect(calls, 0);
    expect(find.byType(Card), findsNothing);
  });
}
