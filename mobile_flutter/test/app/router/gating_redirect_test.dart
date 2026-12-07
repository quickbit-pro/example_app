// Tenant-flag redirects: Rewards deep links follow the referral / voucher
// flags and /send follows the wallet-outflows / bank-transfer flags. While
// the tenant config is not loaded nothing is redirected.
import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/app/router/app_router.dart';
import 'package:mobile_flutter/app/routes.dart';
import 'package:mobile_flutter/core/api/auth_token_provider.dart';
import 'package:mobile_flutter/core/models/banking_models.dart';
import 'package:mobile_flutter/core/models/platform_models.dart';
import 'package:mobile_flutter/features/auth/application/auth_providers.dart';
import 'package:mobile_flutter/features/auth/data/auth_api.dart';
import 'package:mobile_flutter/features/banking/application/banking_providers.dart';
import 'package:mobile_flutter/features/platform/application/platform_providers.dart';
import 'package:mobile_flutter/features/rewards/domain/rewards_models.dart';

final _profile = UserProfile.fromJson(const {
  'id': 'customer',
  'accountType': 'personal',
  'kycStatus': 'approved',
});

class _Auth extends AuthController {
  @override
  Future<AuthState> build() async => const AuthState(
        session: AuthSession(
          accessToken: 'test-token',
          refreshToken: '',
          userName: 'Customer',
          email: 'customer@example.test',
        ),
      );
}

MobileTenantConfig _config({
  bool referrals = false,
  bool vouchers = false,
  bool outflows = false,
  bool equalsMoney = true,
}) =>
    MobileTenantConfig.fromJson({
      'features': {
        'referralsEnabled': referrals,
        'vouchersEnabled': vouchers,
        'walletOutflowsEnabled': outflows,
        'equalsMoneyEnabled': equalsMoney,
      }
    });

/// Starts the real router with the given config (null = never loads) and
/// returns where [target] ends up.
Future<String> _landing(
  WidgetTester tester,
  MobileTenantConfig? config,
  String target,
) async {
  final container = ProviderContainer(overrides: [
    authControllerProvider.overrideWith(_Auth.new),
    authTokenProvider.overrideWith((ref) => 'test-token'),
    bankingProfileProvider.overrideWith((ref) async => _profile),
    dashboardProvider.overrideWith((ref) async => DashboardSnapshot(
          profile: _profile,
          accounts: const [],
          cards: const [],
          transactions: const [],
          onboarding: const [],
        )),
    currentTierProvider.overrideWith((ref) async =>
        PlatformResource.fromJson(const {'Id': 7, 'Name': 'Basic'})),
    mobileTenantConfigProvider.overrideWith((ref) {
      if (config == null) return Completer<MobileTenantConfig>().future;
      return Future.value(config);
    }),
  ]);
  addTearDown(container.dispose);
  await container.read(authControllerProvider.future);
  if (config != null) await container.read(mobileTenantConfigProvider.future);
  final router = container.read(routerProvider);
  router.go(target);
  await tester.pumpWidget(UncontrolledProviderScope(
    container: container,
    child: MaterialApp.router(routerConfig: router),
  ));
  await tester.pump(const Duration(milliseconds: 50));
  final landed = router.routeInformationProvider.value.uri.toString();
  // Tear the pages down and let their own timers run out.
  await tester.pumpWidget(const SizedBox());
  await tester.pump(const Duration(seconds: 30));
  return landed;
}

void main() {
  const rewardsRoutes = [
    AppRoutes.rewards,
    AppRoutes.rewardsFriends,
    AppRoutes.rewardsEarnings,
  ];

  testWidgets('the retired Payments screen goes Home', (tester) async {
    expect(await _landing(tester, _config(), AppRoutes.payments),
        AppRoutes.home);
    expect(await _landing(tester, null, AppRoutes.payments), AppRoutes.home);
  });

  testWidgets('rewards routes redirect Home when both features are off',
      (tester) async {
    for (final route in rewardsRoutes) {
      expect(await _landing(tester, _config(), route), AppRoutes.home,
          reason: route);
    }
  });

  testWidgets('voucher-only keeps /rewards but not the referral pages',
      (tester) async {
    final config = _config(vouchers: true);
    expect(
        await _landing(tester, config, AppRoutes.rewards), AppRoutes.rewards);
    expect(await _landing(tester, config, AppRoutes.rewardsFriends),
        AppRoutes.home);
    expect(await _landing(tester, config, AppRoutes.rewardsEarnings),
        AppRoutes.home);
  });

  testWidgets('referral-only and both-on keep every rewards route',
      (tester) async {
    for (final config in [
      _config(referrals: true),
      _config(referrals: true, vouchers: true),
    ]) {
      for (final route in rewardsRoutes) {
        expect(await _landing(tester, config, route), route);
      }
    }
  });

  testWidgets('nothing is redirected while the config is loading',
      (tester) async {
    for (final route in [...rewardsRoutes, AppRoutes.peer]) {
      expect(await _landing(tester, null, route), route, reason: route);
    }
  });

  testWidgets('/send needs outflows or bank transfers; requests need outflows',
      (tester) async {
    expect(await _landing(tester, _config(equalsMoney: false), AppRoutes.peer),
        AppRoutes.home);
    expect(await _landing(tester, _config(), AppRoutes.peer), AppRoutes.peer);
    expect(
        await _landing(tester, _config(outflows: true, equalsMoney: false),
            AppRoutes.peer),
        AppRoutes.peer);
    expect(await _landing(tester, _config(), AppRoutes.peerRequest),
        AppRoutes.home);
    expect(
        await _landing(tester, _config(outflows: true), AppRoutes.peerRequest),
        AppRoutes.peerRequest);
  });
}
