import 'package:dio/dio.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_flutter/features/peer/presentation/peer_widgets.dart';

void main() {
  String text(Map<String, dynamic> body, [int status = 400]) {
    final request = RequestOptions(path: '/peer/send');
    return peerErrorText(DioException(
        requestOptions: request,
        response: Response(
            requestOptions: request, statusCode: status, data: body)));
  }

  const generic = 'We could not complete that request. Please try again.';

  test('prefers the title over a JSON detail', () {
    expect(
        text({
          'title': 'Your money was returned. Support will restore your balance.',
          'detail':
              '{"message":"Active payment mandate","code":"UNAUTHORIZED_TRANSFER"}',
        }),
        'Your money was returned. Support will restore your balance.');
  });

  test('never shows a JSON-only detail', () {
    expect(
        text({'detail': '{"message":"Active payment mandate","code":"X"}'}),
        generic);
    expect(text({'detail': '[1,2]'}), generic);
    expect(text({'detail': 'prefix {"a":1}'}), generic);
  });

  test('shows a clean detail when nothing better exists', () {
    expect(text({'detail': 'Please wait 12 seconds before sending again.'}),
        'Please wait 12 seconds before sending again.');
  });

  test('message beats detail', () {
    expect(text({'message': 'Insufficient balance', 'detail': 'Other text'}),
        'Insufficient balance');
  });
}
