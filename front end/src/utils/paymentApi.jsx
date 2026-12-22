import { apiUrl, getApiSessionToken, PAYMENT_API_CONTRACTS, readJwtClaims, readJwtRole } from '../config/api';

export const unwrapPaymentData = value => {
  let result = value;
  for (let depth = 0; depth < 5; depth++) {
    const next = result?.data ?? result?.result;
    if (next == null || typeof next !== 'object') break;
    result = next;
  }
  return result;
};

export const paymentRecordList = value => {
  const data = unwrapPaymentData(value);
  if (Array.isArray(data)) return data;
  for (const key of ['items', 'records', 'results', 'transactions', 'disputes', 'purchases', 'hospitals', 'admins', 'settlements', 'rows']) {
    if (Array.isArray(data?.[key])) return data[key];
  }
  return data && typeof data === 'object' ? [data] : [];
};

export const positiveRecordId = (value, label = 'Record ID') => {
  const text = String(value ?? '').trim();
  if (!/^[1-9]\d*$/.test(text)) throw new Error(`${label} must be a positive whole number.`);
  // Keep IDs as strings so int64 refund/dispute IDs never lose precision.
  return text;
};

export const paymentAmount = value => {
  const text = String(value ?? '').trim();
  if (!/^\d+(\.\d{1,2})?$/.test(text) || !Number.isFinite(Number(text)) || Number(text) <= 0 || !Number.isSafeInteger(Math.round(Number(text) * 100))) {
    throw new Error('Enter an amount greater than zero with at most two decimal places.');
  }
  return Number(text);
};

export const paymentDateQuery = ({ from, to, mode } = {}, includeMode = true) => {
  if (from && to && from > to) throw new Error('The start date must be before the end date.');
  return {
    ...(from ? { from: new Date(`${from}T00:00:00`).toISOString() } : {}),
    ...(to ? { to: new Date(`${to}T23:59:59.999`).toISOString() } : {}),
    ...(includeMode && mode ? { mode } : {}),
  };
};

export const hospitalPaymentExportQuery = ({ from, to } = {}) => ({
  ...(from ? { fromUtc: from } : {}),
  ...(to ? { toUtc: to } : {}),
});

export const merchantSettingsBody = form => {
  const merchantName = String(form.merchantName || '').trim();
  if (!merchantName || merchantName.length > 150) throw new Error('Enter a merchant name of up to 150 characters.');
  if (!['Test', 'Live'].includes(form.mode)) throw new Error('Select Test or Live mode.');
  const body = { merchantName, mode: form.mode, isEnabled: Boolean(form.isEnabled) };
  for (const key of ['credentialReference', 'appId', 'secretKey']) {
    const value = String(form[key] || '').trim();
    if (value) body[key] = value;
  }
  if (body.secretKey && !body.appId) throw new Error('Enter the App ID together with the new secret key.');
  return body;
};

export const merchantSettingsCreateBody = form => {
  const { isEnabled, ...body } = merchantSettingsBody(form);
  for (const key of ['appId', 'secretKey']) {
    if (!body[key]) throw new Error(`${key === 'appId' ? 'Cashfree App ID' : 'Cashfree Secret Key'} is required to create merchant settings.`);
  }
  return body;
};

export const hospitalPaymentRecoveryRequest = request => {
  const source = request?.paymentSource ?? request?.paymentType;
  const orderId = request?.orderId ?? request?.localOrderId;
  const qrId = request?.qrId;
  const toApiId = (value, label) => {
    if (value == null || value === '') return undefined;
    const number = Number(value);
    if (!Number.isSafeInteger(number) || number <= 0) throw new Error(`${label} must be a positive whole number within the supported range.`);
    return number;
  };
  return {
    ...(source ? { paymentSource: source } : {}),
    ...(request?.gatewayPaymentId ? { gatewayPaymentId: String(request.gatewayPaymentId).trim() } : {}),
    ...(orderId ? { orderId: toApiId(orderId, 'Order ID') } : {}),
    ...(qrId ? { qrId: toApiId(qrId, 'QR ID') } : {}),
  };
};

export const validateSettlementRows = (rows, cms) => {
  if (!Array.isArray(rows) || !rows.length) throw new Error('Choose a settlement file containing at least one row.');
  return rows.map((row, index) => {
    const fail = message => { throw new Error(`Settlement row ${index + 1}: ${message}`); };
    const gatewayPaymentId = String(row.gatewayPaymentId ?? '').trim();
    const settlementId = String(row.settlementId ?? '').trim();
    if (!gatewayPaymentId || !settlementId) fail('payment and settlement IDs are required.');
    const result = { gatewayPaymentId, settlementId };
    for (const key of ['grossAmount', 'feeAmount', 'taxAmount']) {
      const value = String(row[key] ?? '').trim();
      if (!/^\d+(\.\d{1,2})?$/.test(value) || !Number.isFinite(Number(value)) || !Number.isSafeInteger(Math.round(Number(value) * 100))) fail(`${key} must be a nonnegative amount with at most two decimals.`);
      result[key] = Number(value);
    }
    if (Math.round(result.feeAmount * 100) + Math.round(result.taxAmount * 100) > Math.round(result.grossAmount * 100)) fail('fees and tax exceed the gross amount.');
    const date = new Date(row.settledAt);
    if (!row.settledAt || Number.isNaN(date.getTime())) fail('a valid settlement date is required.');
    result.settledAt = date.toISOString();
    if (cms) {
      const purchaseId = positiveRecordId(row.purchaseId, 'Purchase ID');
      if (!Number.isSafeInteger(Number(purchaseId))) fail('purchase ID exceeds the supported numeric range.');
      if (!['Test', 'Live'].includes(String(row.mode))) fail('mode must be Test or Live.');
      result.purchaseId = Number(purchaseId);
      result.mode = row.mode;
    }
    return result;
  });
};

// Never show merchant credentials or tokens in generic server result tables.
export const publicPaymentData = value => {
  if (Array.isArray(value)) return value.map(publicPaymentData);
  if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value)
    .filter(([key]) => !/secret|token|signature|password|authorization/i.test(key))
    .map(([key, item]) => [key, publicPaymentData(item)]));
  return value;
};


// Inject URL, session and transport dependencies so requests can be tested without payments.
export const createPaymentApiClient = ({ url, getToken, fetchImpl = (input, init) => globalThis.fetch(input, init) }) => async (
  operation, { params = {}, query = {}, body, file, signal, idempotencyKey } = {},
) => {
  const contract = PAYMENT_API_CONTRACTS[operation];
  if (!contract) throw new Error(`Unsupported payment operation: ${operation}`);
  if (contract.disabled) throw new Error('This operation is disabled by the payment API.');
  const path = contract.path.replace(/\{([^}]+)\}/g, (_, name) => {
    const value = params[name];
    if (value == null || String(value).trim() === '') throw new Error(`${name} is required.`);
    return encodeURIComponent(String(value));
  });
  if (operation === 'POST cms/payments/reports/settlements/sync' && query.mode !== 'Live') throw new Error('CMS settlement sync requires Live mode.');
  const search = new URLSearchParams();
  for (const [name, value] of Object.entries(query)) {
    if (!contract.query.includes(name)) throw new Error(`Unsupported query parameter: ${name}`);
    if (value != null && value !== '') search.set(name, String(value));
  }
  if (body != null && !contract.fields) throw new Error('This operation does not accept a JSON body.');
  if (contract.fields) {
    if (!body || typeof body !== 'object' || Array.isArray(body)) throw new Error('A JSON request body is required.');
    for (const name of Object.keys(body)) {
      if (!contract.fields.includes(name)) throw new Error(`Unsupported request field: ${name}`);
    }
    for (const name of contract.required) {
      if (body[name] == null || body[name] === '') throw new Error(`${name} is required.`);
    }
  }
  const headers = { Accept: 'application/json', 'ngrok-skip-browser-warning': 'true' };
  if (contract.auth !== 'public') {
    const token = getToken(contract.auth);
    if (!token) throw new Error('Sign in with the required account to continue.');
    headers.Authorization = `Bearer ${token}`;
  }
  if (contract.idempotent) {
    if (!idempotencyKey) throw new Error('An Idempotency-Key is required.');
    headers['Idempotency-Key'] = idempotencyKey;
  }
  let requestBody;
  if (contract.upload) {
    if (!file) throw new Error('An evidence file is required.');
    if (!['application/pdf', 'image/jpeg', 'image/png'].includes(file.type)) throw new Error('Choose a PDF, JPG or PNG evidence file.');
    requestBody = new FormData();
    requestBody.append('file', file);
  } else if (body != null) {
    headers['Content-Type'] = 'application/json';
    requestBody = JSON.stringify(body);
  }
  const queryString = search.toString();
  // Never retry writes: a timeout may follow a successful gateway operation.
  const response = await fetchImpl(`${url(path)}${queryString ? `?${queryString}` : ''}`, {
    method: contract.method, headers, body: requestBody, signal, cache: 'no-store',
  });
  if (contract.responseType === 'blob') {
    if (!response.ok) {
      const payload = await response.text();
      let parsed = payload;
      try { parsed = JSON.parse(payload); } catch { /* retain server text */ }
      const error = new Error(parsed?.message || parsed?.title || parsed?.error || `Request failed (${response.status}).`);
      error.status = response.status;
      error.payload = parsed;
      throw error;
    }
    return { blob: await response.blob(), contentDisposition: response.headers.get('content-disposition') || '' };
  }
  const text = await response.text();
  let payload = null;
  if (text) {
    try { payload = JSON.parse(text); } catch { payload = text; }
  }
  if (!response.ok) {
    const error = new Error(payload?.message || payload?.title || payload?.error || `Request failed (${response.status}).`);
    error.status = response.status;
    error.payload = payload;
    throw error;
  }
  if (payload?.success === false || payload?.isSuccess === false || payload?.data?.success === false || payload?.data?.isSuccess === false) {
    const error = new Error(payload?.message || payload?.data?.message || 'The payment request was not accepted.');
    error.payload = payload; throw error;
  }
  return payload;
};

let scriptPromise;
export const loadCashfree = () => {
  if (window.Cashfree) return Promise.resolve(window.Cashfree);
  if (!scriptPromise) scriptPromise = new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = 'https://sdk.cashfree.com/js/v3/cashfree.js'; script.async = true;
    script.onload = () => window.Cashfree ? resolve(window.Cashfree) : reject(new Error('Cashfree checkout is unavailable.'));
    script.onerror = () => { script.remove(); reject(new Error('Cashfree checkout could not be loaded.')); };
    document.head.appendChild(script);
  }).catch(error => { scriptPromise = undefined; throw error; });
  return scriptPromise;
};
const readLocalOrderId = (value, checkout) => {
  const raw =
    value?.localOrderId ??
    value?.LocalOrderId ??
    value?.order?.localOrderId ??
    value?.order?.LocalOrderId ??
    checkout?.localOrderId ??
    checkout?.LocalOrderId ??
    null;
  if (typeof raw !== 'string') return raw ?? undefined;
  const trimmed = raw.trim();
  return trimmed || undefined;
};
export const readCheckoutOrder = response => {
  const value = unwrapPaymentData(response);
  const checkout = value?.checkoutOptions ?? value?.checkout ?? value;
  const paymentSessionId = checkout?.paymentSessionId ?? checkout?.payment_session_id ?? value?.paymentSessionId ?? value?.payment_session_id;
  const mode = String(checkout?.mode ?? value?.mode ?? '').toLowerCase();
  if (!paymentSessionId || typeof paymentSessionId !== 'string') throw new Error('The payment response is missing its Cashfree payment session ID.');
  if (!['test', 'live', 'sandbox', 'production'].includes(mode)) throw new Error('The payment response must specify its Cashfree mode.');
  return { localOrderId: readLocalOrderId(value, checkout), options: { paymentSessionId, mode: ['live', 'production'].includes(mode) ? 'production' : 'sandbox' } };
};
const readCheckoutOrderMetadata = response => {
  const value = unwrapPaymentData(response);
  const checkout = value?.checkoutOptions ?? value?.checkout ?? value;
  return {
    orderId: value?.orderId ?? value?.gatewayOrderId ?? checkout?.orderId ?? checkout?.gatewayOrderId ?? null,
    localOrderId: readLocalOrderId(value, checkout) ?? null,
    purchaseId: value?.purchaseId ?? checkout?.purchaseId ?? null,
  };
};
const prepareCashfreeSdkSession = (response, logPrefix = '[CashfreeCheckout]') => {
  const { options } = readCheckoutOrder(response);
  const metadata = readCheckoutOrderMetadata(response);
  const hasWindow = typeof window !== 'undefined';
  const currentLocation = hasWindow ? window.location : undefined;
  const browserOrigin = String(currentLocation?.origin || '');
  const browserHostname = String(currentLocation?.hostname || '');
  const browserProtocol = String(currentLocation?.protocol || '');

  if (typeof console !== 'undefined' && typeof console.info === 'function') {
    console.info(`${logPrefix} Initializing checkout`, {
      origin: browserOrigin || '(unavailable)',
      hostname: browserHostname || '(unavailable)',
      protocol: browserProtocol || '(unavailable)',
      mode: options.mode,
      orderId: metadata.orderId,
      localOrderId: metadata.localOrderId,
      purchaseId: metadata.purchaseId,
      hasPaymentSessionId: Boolean(options.paymentSessionId),
    });
  }

  const isWwwPulseleef = /^www\.pulseleef\.com$/i.test(browserHostname);
  const isInsecurePulseleef = /^pulseleef\.com$/i.test(browserHostname) &&
    (browserProtocol === 'http:' || /^http:\/\//i.test(browserOrigin));
  if (options.mode === 'production' && hasWindow && (isWwwPulseleef || isInsecurePulseleef)) {
    const targetUrl = `https://pulseleef.com${currentLocation?.pathname || ''}${currentLocation?.search || ''}${currentLocation?.hash || ''}`;
    try {
      if (typeof currentLocation?.replace === 'function') {
        currentLocation.replace(targetUrl);
      } else if (currentLocation) {
        currentLocation.href = targetUrl;
      }
    } catch {
      // Fall through to explicit error when navigation is restricted in non-browser runtimes.
    }
    throw new Error('Cashfree live checkout must open from https://pulseleef.com. Redirecting to the verified domain.');
  }

  if (
    options.mode === 'production' &&
    browserOrigin &&
    browserOrigin !== 'https://pulseleef.com' &&
    typeof console !== 'undefined' &&
    typeof console.warn === 'function'
  ) {
    console.warn(`${logPrefix} Production checkout origin differs from https://pulseleef.com`, {
      expectedOrigin: 'https://pulseleef.com',
      actualOrigin: browserOrigin,
      orderId: metadata.orderId,
      localOrderId: metadata.localOrderId,
    });
  }

  return { options, metadata, browserOrigin };
};

export const runVerifiedCheckout = async ({ response, verify, load = loadCashfree }) => {
  const { options, metadata, browserOrigin } = prepareCashfreeSdkSession(response, '[CashfreeCheckout]');

  const Cashfree = await load();
  const result = await Cashfree({ mode: options.mode }).checkout({ paymentSessionId: options.paymentSessionId, redirectTarget: '_modal' });
  if (result?.error) {
    if (typeof console !== 'undefined' && typeof console.error === 'function') {
      console.error('[CashfreeCheckout] Checkout failed', {
        origin: browserOrigin || '(unavailable)',
        mode: options.mode,
        orderId: metadata.orderId,
        localOrderId: metadata.localOrderId,
        purchaseId: metadata.purchaseId,
        code: result.error.code ?? null,
        type: result.error.type ?? null,
        message: result.error.message ?? null,
      });
    }
    const checkoutError = new Error(result.error.message || 'Checkout was not completed. Check payment status before retrying.');
    checkoutError.code = result.error.code ?? null;
    checkoutError.checkoutCancelled = true;
    checkoutError.checkoutError = result.error;
    checkoutError.orderId = metadata.orderId;
    checkoutError.purchaseId = metadata.purchaseId;
    throw checkoutError;
  }
  // The backend checks Cashfree and allocates the payment; SDK completion is not proof of payment.
  return verify({});
};

export const runVerifiedUpiQrElement = async ({
  response,
  mountTarget,
  onController,
  onReady,
  onQrDisplayed,
  verify,
  load = loadCashfree,
  size = '220px',
}) => {
  const { options, metadata, browserOrigin } = prepareCashfreeSdkSession(response, '[CashfreeElementsQR]');
  if (!mountTarget) {
    throw new Error('QR display container is not ready.');
  }

  const Cashfree = await load();
  const cashfree = Cashfree({ mode: options.mode });
  if (typeof cashfree?.create !== 'function' || typeof cashfree?.pay !== 'function') {
    throw new Error('Cashfree Elements SDK (upiQr) is unavailable. Reload the page before retrying.');
  }

  const upiQr = cashfree.create('upiQr', {
    values: { size },
  });

  let disposed = false;
  let readySettled = false;
  let rejectReadyRef = null;
  const destroy = () => {
    disposed = true;
    if (!readySettled && rejectReadyRef) {
      readySettled = true;
      const cancelError = new Error('Cashfree UPI QR component unmounted.');
      cancelError.aborted = true;
      rejectReadyRef(cancelError);
    }
    try {
      upiQr?.destroy?.();
    } catch {
      try {
        upiQr?.unmount?.();
      } catch {
        // Ignore teardown errors when DOM node is already removed.
      }
    }
  };
  onController?.({ destroy });

  const readyPromise = new Promise((resolve, reject) => {
    rejectReadyRef = reject;
    const onLoadError = (data) => {
      if (readySettled) return;
      readySettled = true;
      const errObj = data?.error || data || {};
      const err = new Error(errObj?.message || 'Cashfree UPI QR element failed to load.');
      err.code = errObj?.code ?? null;
      err.gatewayError = errObj;
      reject(err);
    };
    const onReadyEvent = (data) => {
      if (readySettled) return;
      readySettled = true;
      onReady?.(data);
      resolve(data);
    };

    if (typeof upiQr.on === 'function') {
      upiQr.on('loaderror', onLoadError);
      upiQr.on('ready', onReadyEvent);
      upiQr.on('paymentrequested', (data) => {
        if (!disposed) onQrDisplayed?.(data);
      });
    } else {
      readySettled = true;
      resolve();
    }

    upiQr.mount(mountTarget);
  });

  await readyPromise;
  if (disposed) return null;

  let payResult;
  try {
    payResult = await cashfree.pay({
      paymentMethod: upiQr,
      paymentSessionId: options.paymentSessionId,
      redirect: 'if_required',
    });
  } catch (failure) {
    payResult = failure && typeof failure === 'object'
      ? (failure.error ? failure : { error: failure })
      : { error: { message: 'Cashfree UPI QR payment could not be initiated.' } };
  }

  if (disposed) return null;

  const payError = payResult?.error;
  if (payError) {
    if (typeof console !== 'undefined' && typeof console.error === 'function') {
      console.error('[CashfreeElementsQR] Payment failed', {
        origin: browserOrigin || '(unavailable)',
        mode: options.mode,
        orderId: metadata.orderId,
        localOrderId: metadata.localOrderId,
        code: payError.code ?? null,
        type: payError.type ?? null,
        message: payError.message ?? null,
      });
    }
    const err = new Error(payError.message || 'UPI QR payment could not be completed. Check payment status before retrying.');
    err.code = payError.code ?? null;
    err.gatewayError = payError;
    throw err;
  }

  if (payResult?.paymentDetails) {
    return verify({});
  }
  return payResult ?? null;
};


const getToken = (scope) => {
  if (!['patient', 'superadmin'].includes(scope)) return getApiSessionToken();
  const roleKeys = scope === 'patient' ? ['patientToken'] : ['superAdminToken'];
  for (const key of [...roleKeys, 'token']) {
    for (const storage of [sessionStorage, localStorage]) {
      const token = storage.getItem(key);
      if (token) return token;
    }
  }
  return '';
};

export const paymentApi = createPaymentApiClient({ url: apiUrl, getToken });

export const registerAdmin = (body) => paymentApi('POST auth/admin/register', { body });
export const verifyAdminRegistrationOtp = (body) => paymentApi('POST auth/admin/verify-otp', { body });
export const resendAdminRegistrationOtp = (body) => paymentApi('POST auth/admin/resend-otp', { body });
export const createHospitalPaymentOrder = (body) => paymentApi('POST hospital-payments/orders', { body });
export const fetchHospitalPaymentGatewayStatus = () => paymentApi('GET hospital-payments/gateway-status');
export const fetchHospitalPaymentOrder = (localOrderId) => paymentApi('GET hospital-payments/orders/{localOrderId}', { params: { localOrderId } });
export const fetchHospitalBillingOrders = (billingId) => paymentApi('GET hospital-payments/bills/{billingId}/orders', { params: { billingId } });
export const cancelHospitalPaymentOrder = (localOrderId) => paymentApi('POST hospital-payments/orders/{localOrderId}/cancel', { params: { localOrderId } });
export const readHospitalRecoveryState = (value) => {
  const payload = unwrapPaymentData(value);
  if (!payload || typeof payload !== 'object') return null;
  const status = String(payload.status || '').trim();
  const gatewayOrderStatus = String(payload.gatewayOrderStatus || '').trim().toUpperCase();
  const terminationRequested = Boolean(
    payload.terminationRequested ||
    payload.isTerminationPending ||
    status === 'TerminationRequested' ||
    gatewayOrderStatus === 'TERMINATION_REQUESTED'
  );
  const reservationReleased = Boolean(
    payload.reservationReleased ||
    payload.reservationReleaseConfirmed ||
    status === 'Cancelled'
  );
  const canRetryPayment = typeof payload.canRetryPayment === 'boolean'
    ? payload.canRetryPayment
    : reservationReleased;
  return {
    localOrderId: String(payload.localOrderId ?? payload.LocalOrderId ?? '').trim(),
    status,
    gatewayOrderStatus,
    gatewayPaymentStatus: payload.gatewayPaymentStatus ? String(payload.gatewayPaymentStatus) : null,
    paymentSessionId: payload.paymentSessionId ?? null,
    terminationRequested,
    requiresReconciliation: Boolean(payload.requiresReconciliation || terminationRequested),
    canCancelOrder: typeof payload.canCancelOrder === 'boolean'
      ? payload.canCancelOrder
      : typeof payload.canCancel === 'boolean'
        ? payload.canCancel
        : !terminationRequested && status !== 'Captured' && status !== 'Cancelled',
    canVerify: typeof payload.canVerify === 'boolean'
      ? payload.canVerify
      : status !== 'Captured' && status !== 'Cancelled',
    canResumePayment: Boolean(
      payload.canResumePayment ?? (payload.canResumeQr || payload.canResumeCheckout)
    ),
    canRetryPayment,
    reservationReleased,
    availableAmount: payload.availableAmount != null ? Number(payload.availableAmount) : null,
    paymentConfirmed: Boolean(payload.paymentConfirmed),
    message: typeof payload.message === 'string' ? payload.message : '',
  };
};
export const desktopQrClientContext = (nav = typeof navigator !== 'undefined' ? navigator : {}) => {
  const ua = String(nav?.userAgent || '');
  const platform = String(nav?.platform || nav?.userAgentData?.platform || ua);
  let desktopBrowser = 'others';
  if (/edg\//i.test(ua)) desktopBrowser = 'edge';
  else if (/chrome|crios|chromium/i.test(ua) && !/opr\//i.test(ua)) desktopBrowser = 'chrome';
  else if (/firefox|fxios/i.test(ua)) desktopBrowser = 'firefox';
  else if (/safari/i.test(ua)) desktopBrowser = 'safari';

  let desktopOs = 'others';
  if (/win/i.test(platform)) desktopOs = 'windows';
  else if (/mac/i.test(platform)) desktopOs = 'macos';
  else if (/linux/i.test(platform) && !/android/i.test(ua)) desktopOs = 'linux';
  return { desktopBrowser, desktopOs };
};
export const verifyHospitalPayment = (body) => {
  const localOrderId = String(body?.localOrderId || '').trim();
  if (!localOrderId) {
    return Promise.reject(
      new Error('Cashfree payment order has not been created yet. Complete payment first before verifying status.')
    );
  }
  return paymentApi('POST hospital-payments/verify', {
    body: { ...body, localOrderId },
  });
};
export const reconcileHospitalRefund = (refundId) => paymentApi('POST hospital-payments/refunds/{refundId}/reconcile', { params: { refundId } });
export const createCmsPaymentOrder = (purchaseId, options = {}) =>
  paymentApi('POST cms/subscription-payments/create-order/{purchaseId}', {
    params: { purchaseId },
    ...(options?.restart === true ? { query: { restart: 'true' } } : {}),
  });
export const resumeCmsSubscriptionPayment = (purchaseId, options = {}) =>
  paymentApi('POST cms/subscription-payments/{purchaseId}/resume', {
    params: { purchaseId },
    ...(options?.restart === true ? { query: { restart: 'true' } } : {}),
  });
export const verifyCmsPayment = (body) => paymentApi('POST cms/subscription-payments/verify', { body });
export const fetchCmsPaymentStatus = (purchaseId, options = {}) =>
  paymentApi('GET cms/subscription-payments/{purchaseId}/status', {
    params: { purchaseId },
    ...(options?.refresh === true ? { query: { refresh: 'true' } } : {}),
  });
export const reconcileCmsSubscriptionPayment = (purchaseId) =>
  paymentApi('POST cms/subscription-payments/{purchaseId}/reconcile', {
    params: { purchaseId },
  });
export const reconcileCmsRefund = (refundId) => paymentApi('POST cms/subscription-payments/refunds/{refundId}/reconcile', { params: { refundId } });

export const fetchAdminOnboarding = () => paymentApi('GET superadmin/admin-onboarding');
export const fetchAdminOnboardingDetails = (adminId) => paymentApi('GET superadmin/admin-onboarding/{adminId}', { params: { adminId } });
export const fetchHospitalMerchantSettings = () => paymentApi('GET hospital/payment-settings');
export const createHospitalMerchantSettings = body => paymentApi('POST hospital/payment-settings', { body });
export const saveHospitalMerchantSettings = (body) => paymentApi('PUT hospital/payment-settings', { body });
export const deleteHospitalMerchantSettings = () => paymentApi('DELETE hospital/payment-settings');
export const fetchHospitalMerchantCredentials = () => paymentApi('GET hospital/payment-settings/credentials');
export const fetchCmsMerchantSettings = () => paymentApi('GET cms-owner/payment-settings');
export const createCmsMerchantSettings = body => paymentApi('POST cms-owner/payment-settings', { body });
export const saveCmsMerchantSettings = (body) => paymentApi('PUT cms-owner/payment-settings', { body });
export const deleteCmsMerchantSettings = () => paymentApi('DELETE cms-owner/payment-settings');
export const fetchCmsMerchantCredentials = () => paymentApi('GET cms-owner/payment-settings/credentials');
export const fetchHospitalOnboarding = () => paymentApi('GET hospital/payment-onboarding');
export const submitHospitalOnboarding = () => paymentApi('POST hospital/payment-onboarding/submit');
export const fetchHospitalOnboardingReviews = () => paymentApi('GET platform/payment-onboarding/hospitals');
export const reviewHospitalOnboarding = (hospitalId, body) => paymentApi('PUT platform/payment-onboarding/hospitals/{hospitalId}', { params: { hospitalId }, body });
export const fetchCmsOnboarding = () => paymentApi('GET platform/payment-onboarding/cms-owner');
export const submitCmsOnboarding = () => paymentApi('POST platform/payment-onboarding/cms-owner/submit');
export const reviewCmsOnboarding = (body) => paymentApi('PUT platform/payment-onboarding/cms-owner', { body });

export const createHospitalRefund = (transactionId, body) => paymentApi('POST hospital-payments/transactions/{transactionId}/refunds', { params: { transactionId }, body });
export const createCmsRefund = (purchaseId, body) => paymentApi('POST cms/subscription-payments/refunds/{purchaseId}', { params: { purchaseId }, body });
export const fetchHospitalPaymentRevenue = (query = {}) => paymentApi('GET hospital-payments/reports/revenue', { query });
export const exportHospitalPaymentReport = (query = {}) => paymentApi('GET hospital-payments/reports/export', { query: hospitalPaymentExportQuery(query) });
export const fetchCmsPaymentRevenue = (query = {}) => paymentApi('GET cms/payments/reports/subscriptions', { query });
export const reconcileHospitalSettlements = (rows) => paymentApi('POST hospital-payments/settlements/reconcile', { body: { rows } });
export const reconcileCmsSettlements = (rows) => paymentApi('POST cms/payments/reports/settlements/reconcile', { body: { rows } });
export const syncHospitalSettlements = (query = {}) => paymentApi('POST hospital-payments/settlements/sync', { query });
export const fetchHospitalReconciliationSettlements = (query = {}) => paymentApi('GET hospital-payments/settlements', { query });


export const reconcileHospitalSettlement = settlementRecordId => paymentApi('POST hospital-payments/settlements/{settlementRecordId}/reconcile', { params: { settlementRecordId } });
export const createHospitalQr = body => paymentApi('POST hospital-payments/qrs', { body });
export const fetchHospitalQr = id => paymentApi('GET hospital-payments/qrs/{id}', { params: { id } });
export const createHospitalPaymentLink = body => paymentApi('POST hospital-payments/links', { body });
export const revokeHospitalPaymentLink = id => paymentApi('POST hospital-payments/links/{id}/revoke', { params: { id } });
export const fetchPublicHospitalPayment = token => paymentApi('GET public/hospital-payments/{token}', { params: { token } });
export const fetchPublicHospitalPaymentStatus = token => paymentApi('GET public/hospital-payments/{token}/status', { params: { token } });
export const fetchHospitalReconciliationCandidates = (query = {}) => paymentApi('GET hospital-payments/reconciliation/candidates', { query });
export const runHospitalPaymentReconciliation = body => paymentApi('POST hospital-payments/reconciliation/run', { body: hospitalPaymentRecoveryRequest(body) });
export const runHospitalPaymentReconciliationBatch = payments => paymentApi('POST hospital-payments/reconciliation/batch', { body: { payments: payments.map(hospitalPaymentRecoveryRequest) } });
export const fetchHospitalReconciliationSummary = (minimumAgeMinutes) => paymentApi('GET hospital-payments/reconciliation/summary', { query: minimumAgeMinutes == null ? {} : { minimumAgeMinutes } });
export const fetchHospitalRecoverySummary = () => paymentApi('GET hospital-payments/recovery/summary');
export const fetchHospitalReconciliationHistory = (limit = 50) => paymentApi('GET hospital-payments/reconciliation/history', { query: { limit } });
export const runHospitalDiscoveredReconciliation = (options = {}) => paymentApi('POST hospital-payments/reconciliation/discovered-batch', {
  query: typeof options === 'number' ? { limit: options } : options,
});
export const syncCmsSettlements = (query = {}) => paymentApi('POST cms/payments/reports/settlements/sync', { query });
export const fetchHospitalDisputes = (query = {}) => paymentApi('GET hospital-payments/disputes', { query });
export const fetchCmsDisputes = (query = {}) => paymentApi('GET cms/payments/reports/disputes', { query });
export const uploadHospitalDisputeEvidence = (disputeId, file, idempotencyKey) => paymentApi('POST hospital-payments/disputes/{disputeId}/documents', { params: { disputeId }, file, idempotencyKey });
export const uploadCmsDisputeEvidence = (disputeId, file) => paymentApi('POST cms/payments/reports/disputes/{disputeId}/documents', { params: { disputeId }, file });
export const contestHospitalDispute = (disputeId, body, idempotencyKey) => paymentApi('POST hospital-payments/disputes/{disputeId}/contest', { params: { disputeId }, body, idempotencyKey });
export const contestCmsDispute = (disputeId, body) => paymentApi('POST cms/payments/reports/disputes/{disputeId}/contest', { params: { disputeId }, body });
export const acceptHospitalDispute = (disputeId, idempotencyKey) => paymentApi('POST hospital-payments/disputes/{disputeId}/accept', { params: { disputeId }, idempotencyKey });
export const acceptCmsDispute = (disputeId) => paymentApi('POST cms/payments/reports/disputes/{disputeId}/accept', { params: { disputeId } });

export const fetchHospitalQrOrder = localOrderId => paymentApi("GET hospital-payments/qrs/orders/{localOrderId}", { params: { localOrderId } });
export const reconcileHospitalQrOrder = (localOrderId, query = {}) => paymentApi("POST hospital-payments/qrs/orders/{localOrderId}/reconcile", { params: { localOrderId }, query });
export const fetchHospitalPaymentLink = id => paymentApi("GET hospital-payments/links/{id}", { params: { id } });
export const reconcileHospitalPaymentLink = id => paymentApi("POST hospital-payments/links/{id}/reconcile", { params: { id } });

export const fetchAppointmentPaymentContext = appointmentId => paymentApi("GET Appointment/{appointmentId}/payment-context", { params: { appointmentId } });
export const fetchPatientAppointmentPaymentStatus = appointmentId => paymentApi("GET patient/appointments/{appointmentId}/payment-status", { params: { appointmentId } });

export const fetchCmsDisputesPaged = query => paymentApi('GET cms/payments/reports/disputes/paged', { query });
export const fetchHospitalDisputesPaged = query => paymentApi('GET hospital-payments/disputes/paged', { query });
export const verifyCmsDisputePayment = disputeId => paymentApi('POST cms/payments/reports/disputes/{disputeId}/verify-payment', { params: { disputeId } });
export const reconcileCmsDispute = disputeId => paymentApi('POST cms/payments/reports/disputes/{disputeId}/reconcile', { params: { disputeId } });
export const validateCmsDisputeAction = (disputeId, action) => paymentApi('POST cms/payments/reports/disputes/{disputeId}/validate-action', { params: { disputeId }, query: { action } });
export const fetchCmsDisputeInbox = query => paymentApi('GET cms/payments/reports/disputes/inbox', { query });
export const fetchCmsSettlements = query => paymentApi('GET cms/payments/reports/settlements', { query });
export const reconcileCmsSettlement = settlementRecordId => paymentApi('POST cms/payments/reports/settlements/{settlementRecordId}/reconcile', { params: { settlementRecordId } });
export const createPatientAppointmentPaymentOrder = (appointmentId, idempotencyKey) => paymentApi('POST patient/appointments/{appointmentId}/payment-order', { params: { appointmentId }, body: { idempotencyKey } });
export const verifyPatientAppointmentPayment = (appointmentId, body = {}) => paymentApi('POST patient/appointments/{appointmentId}/payment-verify', { params: { appointmentId }, body });
export const testMerchantConnection = (cms, body) => paymentApi('POST ' + (cms ? 'cms-owner' : 'hospital') + '/payment-settings/test-connection', { body });
export const resendPurchaseCredentials = id => paymentApi('POST superadmin/pending-admin-creations/{id}/resend-credentials', { params: { id } });

const invoicePaymentDocument = response => {
  let data = response;
  for (let i = 0; i < 5 && (data?.data || data?.result); i++) data = data.data ?? data.result;
  return data?.invoiceSettings ?? data?.invoiceSetting ?? data?.setting ?? data?.settings ?? data ?? {};
};
export const readInvoicePaymentTemplate = value => {
  if (value && typeof value === 'object') return value;
  try { const parsed = JSON.parse(value || '{}'); return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : { selected: value }; }
  catch { return { selected: value || 'billing' }; }
};
const isNonAdminBillingContext = () => {
  if (typeof window === 'undefined') return false;
  const pathname = String(window.location?.pathname || '').toLowerCase();
  if (/^\/(reception|pharmacy|doctor|nurse|lab|patient)(?:\/|$)/.test(pathname)) return true;
  const claims = readJwtClaims(getApiSessionToken());
  const role = readJwtRole(claims);
  return Boolean(role && role !== 'admin');
};

export const loadInvoicePaymentSettings = async ({ activeOnly = false } = {}) => {
  const useBillingEndpoint = Boolean(activeOnly) || isNonAdminBillingContext();
  try {
    const document = invoicePaymentDocument(
      await paymentApi(useBillingEndpoint ? 'GET Billing/payment-instructions' : 'GET InvoiceSettings')
    );
    const template = readInvoicePaymentTemplate(document.invoiceTemplate ?? document.InvoiceTemplate);
    const active = document.paymentInstructions ?? document.PaymentInstructions ?? template.paymentInstructions ?? null;
    const draft = useBillingEndpoint
      ? active
      : (template.paymentInstructionsDraft ?? template.paymentInstructions ?? null);
    return {
      document,
      template,
      active,
      draft,
      exists: Boolean(
        document.exists ??
        document.id ??
        document.Id ??
        document.invoiceSettingsId ??
        document.InvoiceSettingsId ??
        document.invoiceTemplate ??
        document.InvoiceTemplate
      ),
    };
  } catch (error) { if (error.status === 404) return { document: {}, template: {}, active: null, draft: null, exists: false }; throw error; }
};
export const saveInvoicePaymentSettings = async (instructions, activate) => {
  const current = await loadInvoicePaymentSettings();
  const template = { ...current.template, paymentInstructionsDraft: instructions, ...(activate ? { paymentInstructions: instructions } : {}) };
  const fields = ['headerTitle','headerSubtitle','clinicAddress','clinicPhone','clinicEmail','gstNumber','registrationNumber','footerNote','accentColor'];
  const body = Object.fromEntries(fields.filter(key => current.document[key] != null).map(key => [key, current.document[key]]));
  body.invoiceTemplate = JSON.stringify(template);
  if (activate) body.footerNote = instructions.footerText;
  await paymentApi((current.exists ? 'PUT' : 'POST') + ' InvoiceSettings', { body });
  const saved = await loadInvoicePaymentSettings();
  if (JSON.stringify(saved.template.paymentInstructionsDraft) !== JSON.stringify(instructions)) throw new Error('The backend did not retain the payment details. Reload before submitting again.');
  if (activate && JSON.stringify(saved.active) !== JSON.stringify(instructions)) throw new Error('Activation could not be confirmed from the saved settings.');
  return saved;
};

export const fetchInvoiceForCheckout = id => paymentApi("GET Billing/{id}", { params: { id } });
