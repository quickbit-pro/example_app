// Google reCAPTCHA v3 token source; always null on native platforms.
export 'recaptcha_token_stub.dart'
    if (dart.library.js_interop) 'recaptcha_token_web.dart';
