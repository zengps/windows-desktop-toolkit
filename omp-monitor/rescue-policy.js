'use strict';

// Reject explicit permanent request errors, not arbitrary HTTP 400s or connection resets.
function isNonRetryableProviderError(message) {
  return /\b(?:invalid_request_error|context_length_exceeded|prompt_too_long|prompt is too long)\b/i.test(String(message || ''));
}

module.exports = { isNonRetryableProviderError };
