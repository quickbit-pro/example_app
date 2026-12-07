import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../../../app/routes.dart';
import '../../../core/l10n/app_localizations.dart';
import '../application/business_providers.dart';

/// Workflow states in which business verification is locked until the
/// customer pays an opening fee.
bool businessPaymentDue(String? state) =>
    state == 'PAYMENT_REQUIRED' || state == 'DIFFERENCE_REQUIRED';

/// Home reminder for a business account whose opening fee is unpaid.
///
/// The fee is paid on the Business screen. Without this reminder a business
/// customer who leaves that screen has nothing on Home that says why
/// verification cannot start.
class BusinessPaymentNotice extends ConsumerWidget {
  const BusinessPaymentNotice({required this.isBusinessAccount, super.key});

  final bool isBusinessAccount;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    // Personal accounts never call the business workflow endpoint.
    if (!isBusinessAccount) return const SizedBox.shrink();
    final state =
        ref.watch(businessWorkflowProvider).valueOrNull?['state']?.toString();
    if (!businessPaymentDue(state)) return const SizedBox.shrink();

    final theme = Theme.of(context);
    return Padding(
      padding: const EdgeInsets.only(bottom: 16),
      child: Card(
        margin: EdgeInsets.zero,
        color: theme.colorScheme.secondaryContainer,
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                context.tr(state == 'PAYMENT_REQUIRED'
                    ? 'Complete the opening payment to continue.'
                    : 'The remaining opening fee is due.'),
                style: theme.textTheme.titleMedium?.copyWith(
                  color: theme.colorScheme.onSecondaryContainer,
                ),
              ),
              const SizedBox(height: 12),
              FilledButton(
                onPressed: () => context.go(AppRoutes.business),
                child: Text(context.tr('Pay securely with Stripe')),
              ),
            ],
          ),
        ),
      ),
    );
  }
}
