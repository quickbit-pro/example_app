import 'package:flutter_riverpod/flutter_riverpod.dart';

import 'recaptcha_token.dart';

/// Source of reCAPTCHA v3 tokens for the sign-up email-code request.
class RecaptchaService {
  const RecaptchaService();

  /// A fresh token for [action], or null when none can be obtained. Tokens
  /// are single-use and expire after two minutes: ask again for every call.
  Future<String?> token(String siteKey, {String action = 'signup'}) =>
      executeRecaptcha(siteKey, action);
}

final recaptchaServiceProvider =
    Provider<RecaptchaService>((ref) => const RecaptchaService());
