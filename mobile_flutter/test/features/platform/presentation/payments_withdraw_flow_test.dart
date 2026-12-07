import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:mobile_flutter/app/routes.dart';
import 'package:mobile_flutter/core/theme/app_theme.dart';
import 'package:mobile_flutter/features/platform/application/platform_providers.dart';
import 'package:mobile_flutter/features/platform/presentation/payments_screen.dart';
import 'package:mobile_flutter/features/wallets/data/wallet_providers.dart';
import 'package:mobile_flutter/features/wallets/domain/wallet_models.dart';
import 'package:mobile_flutter/flavors.dart';

/// Withdraw and Withdrawal fee used to post to the legacy
/// payments/withdrawals endpoints, which the platform now refuses. Both must
/// open the crypto withdrawal flow (asset picker, fee-and-quota review)
/// instead of the old free-form payment sheet.
void main() {
  Future<void> pumpPayments(
    WidgetTester tester, {
    required String brand,
    required List<HoppaWalletAsset> assets,
  }) async {
    tester.view.physicalSize = const Size(430, 1100);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.reset);

    final router = GoRouter(
      initialLocation: AppRoutes.payments,
      routes: [
        GoRoute(
          path: AppRoutes.payments,
          builder: (_, __) => const PaymentsScreen(),
        ),
      ],
    );
    addTearDown(router.dispose);

    final branding = AppBranding(
      appName: 'Payments test',
      brandId: brand,
      primarySeedHex: '7B6CF6',
      accentSeedHex: 'A78BFA',
      loginBackgroundHex: '',
      themeMode: 'dark',
      fontFamily: '',
      logoAsset: '',
      radiusScale: '1',
      supportEmail: 'support@example.test',
      supportPhone: '',
      legalEntity: 'Payments test',
    );
    await tester.pumpWidget(ProviderScope(
      overrides: [
        paymentsProvider.overrideWith((ref) async => const []),
        mandatesProvider.overrideWith((ref) async => const []),
        paymentRequestsProvider.overrideWith((ref) async => const []),
        hoppaWalletAssetsProvider.overrideWith((ref) async => assets),
      ],
      child: MaterialApp.router(
        theme: buildAppThemes(branding).dark,
        routerConfig: router,
      ),
    ));
    await tester.pumpAndSettle();
  }

  for (final brand in ['generic', 'example']) {
    for (final label in ['Withdraw', 'Withdrawal fee']) {
      testWidgets('$brand "$label" opens the crypto withdrawal flow',
          (tester) async {
        await pumpPayments(tester, brand: brand, assets: const []);

        final action = find.text(label);
        await tester.ensureVisible(action);
        await tester.tap(action);
        await tester.pumpAndSettle();

        // The crypto flow checks for a withdrawable stablecoin balance first.
        expect(
          find.text(
              'You need at least 5 USDT or 5 USDC to withdraw. Buy or deposit first.'),
          findsOneWidget,
        );
        // The legacy free-form sheet is gone.
        expect(find.text('Destination address'), findsNothing);
        expect(find.text('Calculate fee'), findsNothing);
        expect(tester.takeException(), isNull);
      });
    }
  }
}
