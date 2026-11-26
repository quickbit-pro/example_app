// With exactly one of referrals / vouchers on, the Rewards page must not
// render the other feature's "not enabled / not available" card: it names a
// feature the tenant hides.
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/core/theme/app_theme.dart';
import 'package:mobile_flutter/features/platform/application/platform_providers.dart';
import 'package:mobile_flutter/features/rewards/domain/rewards_models.dart';
import 'package:mobile_flutter/features/rewards/presentation/rewards_screen.dart';
import 'package:mobile_flutter/flavors.dart';

const _branding = AppBranding(
  appName: 'Hoppa',
  brandId: 'generic',
  primarySeedHex: '7C5CFF',
  accentSeedHex: '2DD4BF',
  loginBackgroundHex: '',
  themeMode: 'dark',
  fontFamily: '',
  logoAsset: '',
  radiusScale: '1',
  supportEmail: 'support@example.com',
  supportPhone: '',
  legalEntity: 'Hoppa',
);

RewardsSnapshot _snapshot({required bool referrals, required bool vouchers}) =>
    RewardsSnapshot(
      config: MobileTenantConfig(
        companyName: 'Example',
        brandName: 'Example',
        referralsEnabled: referrals,
        referralRegistrationMode: 'code',
        vouchersEnabled: vouchers,
        existingAccountClaimEnabled: false,
        boomFiExchangeEnabled: false,
        walletOutflowsEnabled: false,
        equalsMoneyEnabled: true,
      ),
      voucherStatus: {'enabled': vouchers},
    );

Future<void> _pump(
  WidgetTester tester, {
  required bool referrals,
  required bool vouchers,
}) async {
  tester.view.physicalSize = const Size(390, 1400);
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  final theme = buildAppThemes(_branding).dark;
  await tester.pumpWidget(ProviderScope(
    overrides: [
      mobileTenantConfigProvider.overrideWith((ref) async =>
          _snapshot(referrals: referrals, vouchers: vouchers).config),
      rewardsSnapshotProvider.overrideWith(
          (ref) async => _snapshot(referrals: referrals, vouchers: vouchers)),
    ],
    child: MaterialApp(theme: theme, home: const RewardsScreen()),
  ));
  await tester.pumpAndSettle();
}

void main() {
  const referralsCard = 'Referrals are not enabled';
  const vouchersCard = 'Vouchers are not available';

  testWidgets('voucher-only: no referral "not enabled" card', (tester) async {
    await _pump(tester, referrals: false, vouchers: true);
    expect(find.text(referralsCard), findsNothing);
    expect(find.text(vouchersCard), findsNothing);
    expect(find.byKey(const Key('rewards_voucher_sections')), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('referral-only: no voucher "not available" card', (tester) async {
    await _pump(tester, referrals: true, vouchers: false);
    expect(find.text(vouchersCard), findsNothing);
    expect(find.byKey(const Key('rewards_voucher_sections')), findsNothing);
    // Referrals are on but the programme itself is not: its own state card.
    expect(find.text(referralsCard), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('both off: the page still explains itself', (tester) async {
    await _pump(tester, referrals: false, vouchers: false);
    expect(find.text(referralsCard), findsOneWidget);
    expect(find.text(vouchersCard), findsOneWidget);
    expect(tester.takeException(), isNull);
  });
}
