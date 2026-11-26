// Navigation entries follow the tenant flags: Rewards shows only when
// referrals or vouchers are on (also for the Example brand on a personal
// account), and the desktop rail's Send follows the Home Send quick action.
import 'package:flutter/material.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:mobile_flutter/app/shell/banking_shell.dart';
import 'package:mobile_flutter/core/api/dio_provider.dart';
import 'package:mobile_flutter/core/l10n/app_localizations.dart';
import 'package:mobile_flutter/core/models/banking_models.dart';
import 'package:mobile_flutter/core/theme/app_theme.dart';
import 'package:mobile_flutter/features/banking/application/banking_providers.dart';
import 'package:mobile_flutter/features/platform/application/platform_providers.dart';
import 'package:mobile_flutter/features/rewards/domain/rewards_models.dart';
import 'package:mobile_flutter/flavors.dart';

AppBranding _branding({required String brandId}) => AppBranding(
      appName: 'EXAMPLE',
      brandId: brandId,
      primarySeedHex: '7B6CF6',
      accentSeedHex: 'A78BFA',
      loginBackgroundHex: '',
      themeMode: 'dark',
      fontFamily: '',
      logoAsset: '',
      radiusScale: '1',
      supportEmail: 'support@example.com',
      supportPhone: '',
      legalEntity: 'EXAMPLE',
    );

const _dashboard = DashboardSnapshot(
  profile: UserProfile(
    id: 'u1',
    name: 'Ali Deveci',
    email: 'ali@example.test',
    accountType: 'personal',
    kycStatus: 'approved',
    businessStatus: 'not_started',
    onboardingStatus: 'complete',
  ),
  accounts: [],
  cards: [],
  transactions: [],
  onboarding: [],
);

Widget _app({
  required String brandId,
  required Map<String, dynamic>? features,
}) {
  final branding = _branding(brandId: brandId);
  final themes = buildAppThemes(branding);
  final router = GoRouter(
    initialLocation: '/home',
    routes: [
      ShellRoute(
        builder: (context, state, child) => BankingShell(child: child),
        routes: [
          GoRoute(
            path: '/home',
            builder: (context, state) => const Center(child: Text('page')),
          ),
        ],
      ),
    ],
  );
  return ProviderScope(
    overrides: [
      appConfigProvider.overrideWithValue(AppConfig(
        flavor: AppFlavor.dev,
        apiBaseUrl: 'https://example.invalid',
        branding: branding,
      )),
      mobileTenantConfigProvider.overrideWith((ref) async {
        if (features == null) {
          return Future<MobileTenantConfig>.delayed(const Duration(days: 1));
        }
        return MobileTenantConfig.fromJson({'features': features});
      }),
      dashboardProvider.overrideWith((ref) async => _dashboard),
    ],
    child: MaterialApp.router(
      debugShowCheckedModeBanner: false,
      supportedLocales: appLanguages.map((l) => l.locale),
      localizationsDelegates: const [
        AppLocalizations.delegate,
        GlobalMaterialLocalizations.delegate,
        GlobalWidgetsLocalizations.delegate,
        GlobalCupertinoLocalizations.delegate,
      ],
      theme: themes.light,
      darkTheme: themes.dark,
      themeMode: ThemeMode.dark,
      routerConfig: router,
    ),
  );
}

Future<void> _show(
  WidgetTester tester, {
  required String brandId,
  required Map<String, dynamic>? features,
  required Size size,
}) async {
  tester.view.physicalSize = size;
  tester.view.devicePixelRatio = 1;
  addTearDown(tester.view.reset);
  await tester
      .runAsync(() => AppLocalizations.delegate.load(const Locale('en')));
  await tester.pumpWidget(_app(brandId: brandId, features: features));
  await tester
      .runAsync(() => Future<void>.delayed(const Duration(milliseconds: 100)));
  for (var i = 0; i < 8; i++) {
    await tester.pump(const Duration(milliseconds: 120));
  }
}

void main() {
  const combos = [
    (referrals: false, vouchers: false, shown: false),
    (referrals: false, vouchers: true, shown: true),
    (referrals: true, vouchers: false, shown: true),
    (referrals: true, vouchers: true, shown: true),
  ];

  for (final brandId in ['example', 'whitelabel']) {
    for (final c in combos) {
      testWidgets(
          'Rewards destination, $brandId, referrals=${c.referrals} '
          'vouchers=${c.vouchers}: ${c.shown ? 'shown' : 'hidden'}',
          (tester) async {
        await _show(
          tester,
          brandId: brandId,
          features: {
            'referralsEnabled': c.referrals,
            'vouchersEnabled': c.vouchers,
          },
          size: const Size(390, 800),
        );
        expect(find.text('Home'), findsWidgets);
        expect(find.text('Rewards'), c.shown ? findsWidgets : findsNothing);
        expect(tester.takeException(), isNull);
      });
    }
  }

  testWidgets('Rewards is hidden while the tenant config is loading',
      (tester) async {
    await _show(tester,
        brandId: 'example', features: null, size: const Size(390, 800));
    expect(find.text('Home'), findsWidgets);
    expect(find.text('Rewards'), findsNothing);
    await tester.pumpWidget(const SizedBox());
    await tester.pump(const Duration(days: 2));
  });

  for (final c in const [
    (outflows: false, equalsMoney: false, send: false),
    (outflows: true, equalsMoney: false, send: true),
    (outflows: false, equalsMoney: true, send: true),
    (outflows: true, equalsMoney: true, send: true),
  ]) {
    testWidgets(
        'desktop rail Send: outflows=${c.outflows} equalsMoney=${c.equalsMoney}',
        (tester) async {
      await _show(
        tester,
        brandId: 'example',
        features: {
          'walletOutflowsEnabled': c.outflows,
          'equalsMoneyEnabled': c.equalsMoney,
        },
        size: const Size(1024, 800),
      );
      expect(find.byTooltip('Send'), c.send ? findsOneWidget : findsNothing);
      expect(tester.takeException(), isNull);
    });
  }

  testWidgets('desktop rail Send is hidden while the config is loading',
      (tester) async {
    await _show(tester,
        brandId: 'example', features: null, size: const Size(1024, 800));
    expect(find.byTooltip('Home'), findsOneWidget);
    expect(find.byTooltip('Send'), findsNothing);
    await tester.pumpWidget(const SizedBox());
    await tester.pump(const Duration(days: 2));
  });
}
