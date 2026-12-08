String _exchangeName(String value) =>
    value.replaceAll(RegExp(r'\bboom\s*fi\b', caseSensitive: false), 'ZBX');

final _cardProviderName = RegExp(r'\binterlace\b', caseSensitive: false);

/// Public wording for provider names in text the platform supplies: the
/// exchange is "ZBX" and the card provider is the user's "crypto card".
String exchangeProviderDisplayText(String value) {
  final text = _exchangeName(value);
  return text.replaceAllMapped(_cardProviderName, (match) {
    final before = text.substring(0, match.start).trimRight();
    final startsSentence =
        before.isEmpty || RegExp(r'[.!?:]$').hasMatch(before);
    if (startsSentence) return 'Crypto card';
    // "return it to Interlace." names the place, not a kind of thing.
    final standsAlone =
        RegExp(r'^\s*([.,;!?]|$)').hasMatch(text.substring(match.end));
    final afterPreposition =
        RegExp(r'\b(to|from|on|in)$', caseSensitive: false).hasMatch(before);
    return standsAlone && afterPreposition ? 'your crypto card' : 'crypto card';
  });
}

String transactionDisplayTitle(String value) {
  final raw = exchangeProviderDisplayText(value.trim());
  if (raw.isEmpty) return 'Transaction';
  // Classified on the provider's own wording, before it is made public.
  final normalized = _exchangeName(value.trim()).toLowerCase();

  if (normalized.contains('uk.obie.balancetransfer')) {
    return 'Bank transfer';
  }
  if (normalized.contains('interlace withdrawal') &&
      normalized.contains('equals money')) {
    return 'Transfer to fiat account';
  }
  if (normalized.contains('wallet debit')) return 'Wallet debit';
  if (normalized.contains('wallet credit')) return 'Wallet credit';
  if (normalized.startsWith('crypto deposit')) return 'Crypto deposit';
  if (normalized.startsWith('exchange ')) return 'Crypto exchange';
  if (normalized.contains('card top-up') ||
      normalized.contains('card top up')) {
    return 'Card top-up';
  }

  final spaced = raw
      .replaceAll(RegExp(r'[._-]+'), ' ')
      .replaceAllMapped(
        RegExp(r'([a-z0-9])([A-Z])'),
        (match) => '${match.group(1)} ${match.group(2)}',
      )
      .replaceAll(RegExp(r'\s+'), ' ')
      .trim();
  if (spaced.isEmpty) return 'Transaction';
  return '${spaced[0].toUpperCase()}${spaced.substring(1)}';
}

String transactionDisplayStatus(String value) {
  final normalized = value.toLowerCase().replaceAll('_', ' ').trim();
  return switch (normalized) {
    'complete' || 'completed' || 'closed' || 'settled' => 'Completed',
    'pending' || 'processing' || 'in progress' => 'Pending',
    'failed' || 'fail' || 'declined' || 'rejected' => 'Failed',
    'cancelled' || 'canceled' => 'Cancelled',
    '' => 'Processing',
    _ => '${normalized[0].toUpperCase()}${normalized.substring(1)}',
  };
}
