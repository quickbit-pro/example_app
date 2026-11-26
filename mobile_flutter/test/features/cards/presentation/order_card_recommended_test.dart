import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/core/models/platform_models.dart';
import 'package:mobile_flutter/features/cards/presentation/order_card_screen.dart';
import 'package:mobile_flutter/features/platform/application/platform_providers.dart';

import 'card_order_issuer_gate_test.dart' show status;

PlatformResource tierWith(List<Map<String, Object?>> cardTypeTiers) =>
    PlatformResource(
      id: '1',
      title: 'Standard',
      subtitle: '',
      metadata: {'cardTypeTiers': cardTypeTiers},
    );

Map<String, Object?> product(int id, String name, {bool? recommended}) => {
      'cardTypeId': id,
      'isActive': true,
      'cardType': {
        'name': name,
        'isEnabled': true,
        'isVirtual': true,
        'isPhysical': false,
        if (recommended != null) 'isRecommended': recommended,
      },
    };

Future<void> pumpOrderScreen(WidgetTester tester, PlatformResource tier) async {
  await tester.pumpWidget(ProviderScope(overrides: [
    kycDetailedStatusProvider
        .overrideWith((_) async => status('approved', approved: true)),
    currentTierProvider.overrideWith((_) async => tier),
    cardTierProvider('1').overrideWith((_) async => tier),
    tiersProvider.overrideWith((_) async => [tier]),
    budgetsProvider.overrideWith((_) async => []),
  ], child: const MaterialApp(home: OrderCardScreen())));
  await tester.pumpAndSettle();
}

const badge = ValueKey('card-option-recommended');

void main() {
  testWidgets('recommended product is listed first, badged and preselected',
      (tester) async {
    await pumpOrderScreen(
      tester,
      tierWith([
        product(149, 'Alpha Card', recommended: false),
        product(160, 'Bravo Card', recommended: true),
        product(170, 'Charlie Card'),
      ]),
    );

    final picker = find.byWidgetPredicate((widget) =>
        widget is ListView && widget.scrollDirection == Axis.horizontal);
    expect(picker, findsOneWidget);
    Finder inPicker(String name) =>
        find.descendant(of: picker, matching: find.text(name));

    final bravo = tester.getTopLeft(inPicker('Bravo Card')).dx;
    final alpha = tester.getTopLeft(inPicker('Alpha Card')).dx;
    expect(bravo, lessThan(alpha), reason: 'recommended tile comes first');

    expect(find.byKey(badge), findsOneWidget);
    expect(
      find.descendant(
          of: find.byKey(badge), matching: find.text('Recommended')),
      findsOneWidget,
    );
    // The badge sits in the same tile as the recommended product.
    final badgeX = tester.getTopLeft(find.byKey(badge)).dx;
    expect(badgeX, lessThan(alpha));

    // First tile is the default selection, so the recommended one is selected.
    final selected =
        find.descendant(of: picker, matching: find.byIcon(Icons.check_circle));
    expect(selected, findsOneWidget);
    expect(tester.getTopLeft(selected).dx, lessThan(alpha));
    expect(tester.takeException(), isNull);
  });

  testWidgets('no badge and unchanged order when nothing is recommended',
      (tester) async {
    await pumpOrderScreen(
      tester,
      tierWith([
        product(149, 'Alpha Card'),
        product(160, 'Bravo Card', recommended: false),
      ]),
    );

    final picker = find.byWidgetPredicate((widget) =>
        widget is ListView && widget.scrollDirection == Axis.horizontal);
    final alpha = tester
        .getTopLeft(
            find.descendant(of: picker, matching: find.text('Alpha Card')))
        .dx;
    final bravo = tester
        .getTopLeft(
            find.descendant(of: picker, matching: find.text('Bravo Card')))
        .dx;
    expect(alpha, lessThan(bravo));
    expect(find.byKey(badge), findsNothing);
    expect(tester.takeException(), isNull);
  });
}
