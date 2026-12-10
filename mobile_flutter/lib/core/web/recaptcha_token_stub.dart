/// reCAPTCHA v3 does not exist in native builds; the server exempts them.
Future<String?> executeRecaptcha(String siteKey, String action) async => null;
