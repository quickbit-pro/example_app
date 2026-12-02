import 'dart:convert';

/// Idempotency key for one exchange submission.
///
/// The key is kept while the user retries the identical request (an ambiguous
/// timeout must not double-send) and replaced as soon as any field of the
/// submitted payload differs from the one the key was issued for.
class ExchangeIdempotency {
  ExchangeIdempotency({String Function()? generate})
      : _generate = generate ?? _timestampKey;

  final String Function() _generate;
  String? _key;
  String? _fingerprint;

  static String _timestampKey() =>
      'mobile-exchange-${DateTime.now().microsecondsSinceEpoch}';

  /// The key for [payload] (everything except the key itself).
  String keyFor(Map<String, Object?> payload) {
    final fingerprint = jsonEncode(
      Map.fromEntries(
        payload.entries.toList()..sort((a, b) => a.key.compareTo(b.key)),
      ),
    );
    if (_key == null || _fingerprint != fingerprint) {
      _key = _generate();
      _fingerprint = fingerprint;
    }
    return _key!;
  }

  /// Forget the key, e.g. when a returned result proved nothing was sent.
  void renew() {
    _key = null;
    _fingerprint = null;
  }
}
