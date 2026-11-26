import 'package:dio/dio.dart';
import 'package:mobile_flutter/core/l10n/app_localizations.dart';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import '../../../core/api/dio_provider.dart';
import '../../kyc/presentation/unified_cdd_screen.dart';
import '../../platform/application/platform_providers.dart';

/// A null result preserves the existing journey for customers who did not
/// select Exchange during unified onboarding. Never create an application here.
final unifiedExchangeProgressProvider =
    FutureProvider.autoDispose<Map<String, dynamic>?>((ref) async {
  final config = await ref.watch(mobileTenantConfigProvider.future);
  if (!config.unifiedCddOnboardingEnabled) {
    return null;
  }
  final dio = ref.watch(dioProvider);
  final preferences = (await dio.get('$unifiedCddRoot/preferences')).data;
  if (preferences is! Map || preferences['enabled'] is! bool) {
    throw const FormatException('Missing onboarding preferences');
  }
  if (preferences['enabled'] != true || preferences['exchange'] != true) {
    return null;
  }
  final data = (await dio.get(unifiedCddRoot)).data;
  if (data == null) {
    return <String, dynamic>{};
  }
  if (data is! Map) throw const FormatException('Missing onboarding progress');
  return data.map((key, value) {
    final name = key.toString();
    return MapEntry(
        name.isEmpty ? name : name[0].toLowerCase() + name.substring(1), value);
  });
});

/// Says why the status check failed when the server told us; the generic
/// text is kept for everything else.
String exchangeProgressErrorMessage(Object error) {
  final status = error is DioException ? error.response?.statusCode : null;
  if (status == 429) {
    return 'Too many requests. Please wait a moment and try again.';
  }
  if (status == 404 || status == 502 || status == 503) {
    return 'Verification is temporarily unavailable. Please try again shortly.';
  }
  return 'Could not check your Exchange application.';
}

class ExchangeOnboardingPanel extends ConsumerWidget {
  const ExchangeOnboardingPanel({required this.legacy, super.key});
  final Widget legacy;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    void refresh() {
      ref.invalidate(unifiedExchangeProgressProvider);
      ref.invalidate(exchangeOverviewProvider);
      ref.invalidate(exchangeVerificationProvider);
    }

    return ref.watch(unifiedExchangeProgressProvider).when(
          loading: () => const LinearProgressIndicator(),
          error: (error, __) => Card(
              child: Padding(
            padding: const EdgeInsets.all(20),
            child:
                Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
              Text(context.tr(exchangeProgressErrorMessage(error))),
              TextButton(onPressed: refresh, child: Text(context.tr('Check status'))),
            ]),
          )),
          data: (progress) {
            if (progress == null) {
              return legacy;
            }
            final verification =
                ref.watch(exchangeVerificationProvider).asData?.value;
            if ((verification?['hasProviderAccount'] == true ||
                    (verification?['provider'] is Map &&
                        (verification!['provider'] as Map).isNotEmpty)) &&
                verification?['verificationType'] != 'business' &&
                verification?['usesSharedStagingOrganization'] != true) {
              return legacy;
            }
            final state = progress['boomFi']?.toString();
            final staging = state == 'disabled_in_staging';
            final submitted = progress['submissionRequested'] == true;
            final rejected = state == 'rejected';
            return Card(
                child: Padding(
              padding: const EdgeInsets.all(20),
              child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(context.tr('Exchange'),
                        style: Theme.of(context).textTheme.titleLarge),
                    const SizedBox(height: 12),
                    Text(staging
                        ? context.tr('Exchange is unavailable in staging.')
                        : rejected
                            ? context.tr('Your Exchange application needs attention. Contact support.')
                            : submitted
                                ? context.tr('Your Exchange application is in progress. You do not need to activate it again.')
                                : context.tr('Complete your selected-services application to set up Exchange using your existing verification.')),
                    if (!staging && !submitted && !rejected) ...[
                      const SizedBox(height: 16),
                      FilledButton(
                          onPressed: () => context.push('/kyc'),
                          child: Text(context.tr('Continue onboarding'))),
                    ],
                    const SizedBox(height: 12),
                    TextButton(
                        onPressed: refresh, child: Text(context.tr('Check status'))),
                  ]),
            ));
          },
        );
  }
}
