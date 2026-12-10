import 'dart:async';
import 'dart:js_interop';
import 'dart:js_interop_unsafe';

import 'package:web/web.dart' as web;

const _timeout = Duration(seconds: 8);

/// One in-flight or finished script load per site key.
final _loads = <String, Future<bool>>{};

Future<bool> _loadScript(String siteKey) {
  return _loads.putIfAbsent(siteKey, () {
    final done = Completer<bool>();
    final script =
        web.document.createElement('script') as web.HTMLScriptElement
          ..src =
              'https://www.google.com/recaptcha/api.js?render=${Uri.encodeQueryComponent(siteKey)}'
          ..async = true;
    web.EventStreamProviders.loadEvent.forTarget(script).first.then((_) {
      if (!done.isCompleted) done.complete(true);
    });
    web.EventStreamProviders.errorEvent.forTarget(script).first.then((_) {
      script.remove();
      if (!done.isCompleted) done.complete(false);
    });
    web.document.head!.appendChild(script);
    return done.future;
  }).then((loaded) {
    // A blocked or failed load may be retried on the next request.
    if (!loaded) _loads.remove(siteKey);
    return loaded;
  });
}

Future<String?> _execute(String siteKey, String action) async {
  if (!await _loadScript(siteKey)) return null;
  final found = globalContext.getProperty<JSAny?>('grecaptcha'.toJS);
  if (found == null || !found.isA<JSObject>()) return null;
  final grecaptcha = found as JSObject;
  final ready = Completer<void>();
  grecaptcha.callMethod<JSAny?>(
    'ready'.toJS,
    (() {
      if (!ready.isCompleted) ready.complete();
    }).toJS,
  );
  await ready.future;
  final options = JSObject()..setProperty('action'.toJS, action.toJS);
  final token = await grecaptcha
      .callMethod<JSPromise<JSString>>('execute'.toJS, siteKey.toJS, options)
      .toDart;
  final value = token.toDart;
  return value.isEmpty ? null : value;
}

/// Loads Google's script once and returns a fresh single-use token, or null
/// on any failure (blocked script, timeout, exception): the server decides
/// what a missing token means.
Future<String?> executeRecaptcha(String siteKey, String action) async {
  try {
    return await _execute(siteKey, action).timeout(_timeout);
  } catch (_) {
    return null;
  }
}
