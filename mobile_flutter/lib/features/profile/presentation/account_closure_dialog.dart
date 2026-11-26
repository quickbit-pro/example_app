import 'dart:math';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../../../core/l10n/app_localizations.dart';
import '../../../core/widgets/app_states.dart';
import '../../signup/data/visitor_id_store.dart';
import '../../support/data/support_tickets_api.dart';

/// Confirms, then asks support to close the account. Nothing is closed here:
/// the request becomes a support ticket and support contacts the member.
Future<void> showAccountClosureDialog(BuildContext context) => showDialog<void>(
      context: context,
      builder: (_) => const AccountClosureDialog(),
    );

class AccountClosureDialog extends ConsumerStatefulWidget {
  const AccountClosureDialog({super.key});

  @override
  ConsumerState<AccountClosureDialog> createState() =>
      _AccountClosureDialogState();
}

class _AccountClosureDialogState extends ConsumerState<AccountClosureDialog> {
  // One id per confirmation flow: a retry after a failure (or a double tap
  // that raced) lands on the same ticket instead of filing another.
  final _requestId = VisitorIdStore.newVisitorId(Random.secure());
  bool _busy = false;
  Object? _error;

  Future<void> _confirm() async {
    if (_busy) return;
    setState(() {
      _busy = true;
      _error = null;
    });
    try {
      final detail = await ref
          .read(supportTicketsApiProvider)
          .requestAccountClosure(_requestId);
      if (!mounted) return;
      ref.invalidate(supportTicketListProvider);
      final router = GoRouter.of(context);
      Navigator.of(context).pop();
      router.push('/support/${detail.ticket.id}');
    } catch (error) {
      if (mounted) {
        setState(() {
          _error = error;
          _busy = false;
        });
      }
    }
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: Text(context.tr('Request account closure')),
        content: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(context.tr(
                'Our support team will review your request and contact you to confirm before anything is closed. Your account stays open until then.')),
            if (_error != null) ...[
              const SizedBox(height: 12),
              Text(
                context.tr(friendlyErrorMessage(_error!)),
                style: TextStyle(color: Theme.of(context).colorScheme.error),
              ),
            ],
          ],
        ),
        actions: [
          TextButton(
            onPressed: _busy ? null : () => Navigator.of(context).pop(),
            child: Text(context.tr('Cancel')),
          ),
          FilledButton(
            onPressed: _busy ? null : _confirm,
            child: _busy
                ? const SizedBox.square(
                    dimension: 18,
                    child: CircularProgressIndicator(strokeWidth: 2),
                  )
                : Text(
                    context.tr(_error == null ? 'Send request' : 'Try again')),
          ),
        ],
      );
}
