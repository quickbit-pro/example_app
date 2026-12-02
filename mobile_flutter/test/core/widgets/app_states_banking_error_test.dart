import 'dart:async';
import 'package:dio/dio.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/core/widgets/app_states.dart';

void main() {
  String message(Map<String, dynamic> body, int status) {
    final request = RequestOptions(path: '/payouts');
    return friendlyErrorMessage(DioException(
        requestOptions: request,
        response:
            Response(requestOptions: request, statusCode: status, data: body)));
  }

  test('strips the Bad state prefix', () {
    expect(friendlyErrorMessage(StateError('Select a budget first.')),
        'Select a budget first.');
  });

  test('keeps a clean server message instead of classifying its words', () {
    expect(message({'title': 'Beneficiary not found'}, 404),
        'Beneficiary not found');
    expect(message({'title': 'Connection id is invalid'}, 400),
        'Connection id is invalid');
    expect(friendlyErrorMessage(StateError('Beneficiary not found')),
        'Beneficiary not found');
    expect(message({}, 404), 'We could not find that information.');
  });

  test('still classifies real transport failures', () {
    final request = RequestOptions(path: '/x');
    expect(
        friendlyErrorMessage(DioException(
            requestOptions: request, type: DioExceptionType.receiveTimeout)),
        'We could not reach the service. Check your connection and try again.');
    expect(friendlyErrorMessage(TimeoutException('too slow')),
        'We could not reach the service. Check your connection and try again.');
    expect(message({}, 503),
        'The service is temporarily unavailable. Try again shortly.');
  });
}
