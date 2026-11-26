import 'dart:async';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:mobile_flutter/features/profile/presentation/account_closure_dialog.dart';
import 'package:mobile_flutter/features/support/data/support_tickets_api.dart';

const _ticketId = '019d0000-0000-7000-8000-0000000000aa';

SupportTicketDetail _detail() => SupportTicketDetail.fromJson({
      'ticket': {
        'id': _ticketId,
        'subject': 'Account closure request',
        'status': 'awaiting_support',
        'revision': 'revision-1',
        'updatedAt': '2026-09-08T10:00:00Z',
      },
      'messages': [
        {
          'isAdmin': false,
          'body': 'I would like to close my account.',
          'createdAt': '2026-09-07T10:00:00Z'
        },
      ],
    });

class _ClosureApi extends SupportTicketsApi {
  _ClosureApi({this.failures = 0}) : super(Dio());
  final ids = <String>[];
  int failures;
  Completer<void>? gate;

  @override
  Future<SupportTicketDetail> requestAccountClosure(String requestId) async {
    ids.add(requestId);
    await gate?.future;
    if (failures > 0) {
      failures--;
      throw DioException(
        requestOptions: RequestOptions(),
        type: DioExceptionType.connectionError,
      );
    }
    return _detail();
  }
}

Future<GoRouter> _open(WidgetTester tester, _ClosureApi api) async {
  final router = GoRouter(routes: [
    GoRoute(
      path: '/',
      builder: (context, _) => Scaffold(
        body: Center(
          child: TextButton(
            onPressed: () => showAccountClosureDialog(context),
            child: const Text('Open'),
          ),
        ),
      ),
    ),
    GoRoute(
      path: '/support/:id',
      builder: (_, state) => Text('ticket ${state.pathParameters['id']}'),
    ),
  ]);
  addTearDown(router.dispose);
  await tester.pumpWidget(ProviderScope(
    overrides: [supportTicketsApiProvider.overrideWithValue(api)],
    child: MaterialApp.router(routerConfig: router),
  ));
  await tester.tap(find.text('Open'));
  await tester.pumpAndSettle();
  return router;
}

void main() {
  testWidgets('cancel files nothing', (tester) async {
    final api = _ClosureApi();
    await _open(tester, api);
    expect(find.text('Request account closure'), findsOneWidget);
    await tester.tap(find.text('Cancel'));
    await tester.pumpAndSettle();
    expect(api.ids, isEmpty);
    expect(find.byType(AlertDialog), findsNothing);
  });

  testWidgets('confirming files one request and opens the ticket',
      (tester) async {
    final api = _ClosureApi();
    await _open(tester, api);
    await tester.tap(find.text('Send request'));
    await tester.pumpAndSettle();
    expect(api.ids, hasLength(1));
    expect(RegExp(r'^[0-9a-f-]{36}$').hasMatch(api.ids.single), isTrue);
    expect(find.text('ticket $_ticketId'), findsOneWidget);
    expect(find.byType(AlertDialog), findsNothing);
  });

  testWidgets('confirm is disabled while in flight, so a double tap files once',
      (tester) async {
    final api = _ClosureApi()..gate = Completer<void>();
    await _open(tester, api);
    await tester.tap(find.text('Send request'));
    await tester.pump();
    final confirm = tester.widget<FilledButton>(find.byType(FilledButton));
    expect(confirm.onPressed, isNull);
    expect(
        tester
            .widget<TextButton>(find.widgetWithText(TextButton, 'Cancel'))
            .onPressed,
        isNull);
    await tester.tap(find.byType(FilledButton), warnIfMissed: false);
    await tester.pump();
    expect(api.ids, hasLength(1));
    api.gate!.complete();
    await tester.pumpAndSettle();
  });

  testWidgets('a failure shows the usual error and retry reuses the request id',
      (tester) async {
    final api = _ClosureApi(failures: 1);
    await _open(tester, api);
    await tester.tap(find.text('Send request'));
    await tester.pumpAndSettle();
    expect(find.byType(AlertDialog), findsOneWidget);
    expect(find.text('Try again'), findsOneWidget);
    expect(find.textContaining('ticket '), findsNothing);

    await tester.tap(find.text('Try again'));
    await tester.pumpAndSettle();

    expect(api.ids, hasLength(2));
    expect(api.ids[1], api.ids[0]);
    expect(find.text('ticket $_ticketId'), findsOneWidget);
  });

  testWidgets('a new confirmation flow gets a new request id', (tester) async {
    final api = _ClosureApi(failures: 2);
    await _open(tester, api);
    await tester.tap(find.text('Send request'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Cancel'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Open'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Send request'));
    await tester.pumpAndSettle();
    expect(api.ids, hasLength(2));
    expect(api.ids[1], isNot(api.ids[0]));
  });

  test('the API client posts only the request id to the closure endpoint',
      () async {
    final dio = Dio();
    RequestOptions? seen;
    dio.interceptors.add(InterceptorsWrapper(onRequest: (options, handler) {
      seen = options;
      handler.resolve(Response(
        requestOptions: options,
        statusCode: 201,
        data: {
          'ticket': {
            'id': _ticketId,
            'subject': 'Account closure request',
            'status': 'awaiting_support',
            'revision': 'r',
            'updatedAt': '2026-09-08T10:00:00Z',
          },
          'messages': <Object>[],
        },
      ));
    }));
    final detail = await SupportTicketsApi(dio).requestAccountClosure('abc');
    expect(seen!.method, 'POST');
    expect(seen!.path, '/api/v1/mobile/support-tickets/account-closure');
    expect(seen!.data, {'requestId': 'abc'});
    expect(detail.ticket.id, _ticketId);
  });
}
