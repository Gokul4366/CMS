import React, { useEffect, useRef, useState } from 'react';
import { useToast } from '../ToastProvider';
import * as api from '../../utils/paymentApi';
import {
  merchantSettingsBody, paymentAmount, paymentDateQuery, paymentRecordList,
  merchantSettingsCreateBody, positiveRecordId, publicPaymentData, unwrapPaymentData, validateSettlementRows,
} from '../../utils/paymentApi';
import './PaymentAdministration.css';
import PaymentOperations from './PaymentOperations';
import { formatUtcDateTimeIST } from '../../utils/dateTimeFormat';

const label = value => value.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/_/g, ' ');
const textValue = value => {
  if (value == null) return '—';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (typeof value === 'object') return <dl>{Object.entries(value).map(([key, item]) => <React.Fragment key={key}><dt>{label(key)}</dt><dd>{textValue(item)}</dd></React.Fragment>)}</dl>;
  const string = String(value);
  if (/^https?:\/\//i.test(string)) return <a href={string} target="_blank" rel="noopener noreferrer">Open payment resource</a>;
  if (/^data:image\/(png|jpeg|webp);base64,/i.test(string)) return <img src={string} alt="Payment QR code" style={{ maxWidth: 220 }} />;
  return string;
};

function Results({ value }) {
  if (value == null) return null;
  const safe = publicPaymentData(unwrapPaymentData(value));
  if (typeof safe !== 'object') return <p>{String(safe)}</p>;
  const records = paymentRecordList(safe).slice(0, 100);
  const keys = [...new Set(records.flatMap(record => record && typeof record === 'object' ? Object.keys(record) : []))];
  if (!records.length) return <p>No records returned.</p>;
  return <div className="payment-api-results" tabIndex={0} aria-label="Payment request results">
    {keys.length ? <table><thead><tr>{keys.map(key => <th key={key} scope="col">{label(key)}</th>)}</tr></thead><tbody>
      {records.map((record, index) => <tr key={index}>{keys.map(key => <td key={key}>{textValue(record?.[key])}</td>)}</tr>)}
    </tbody></table> : <p>{records.map(String).join(', ')}</p>}
  </div>;
}

const rupee = value => '₹' + Number(value || 0).toFixed(2);
const formatRequestError = failure => {
  const base = failure?.message || 'Unable to complete the request.';
  const p = failure?.payload;
  if (p && p.availableAmount != null) {
    return `${base} Outstanding ${rupee(p.outstandingAmount)} · Reserved: orders ${rupee(p.reservedOrderAmount)}, QRs ${rupee(p.reservedQrAmount)}, links ${rupee(p.reservedPaymentLinkAmount)} · Available ${rupee(p.availableAmount)}.`;
  }
  return base;
};

function useRequest() {
  const lock = useRef(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [result, setResult] = useState(null);
  const run = async action => {
    if (lock.current) return;
    lock.current = true; setBusy(true); setError(''); setResult(null);
    try {
      const response = await action();
      const value = unwrapPaymentData(response);
      if (value?.success === false || value?.isSuccess === false) throw new Error(value.message || 'The request was not accepted.');
      setResult(response ?? { message: 'Request completed. Refresh the saved status to confirm the result.' });
      return { ok: true, response };
    } catch (failure) { setError(formatRequestError(failure)); return { ok: false }; }
    finally { lock.current = false; setBusy(false); }
  };
  return { busy, error, result, run, setError, setResult };
}

const RequestStatus = ({ request }) => <>
  {request.busy && <p role="status">Processing request...</p>}
  {request.error && <p role="alert">{request.error}</p>}
  <Results value={request.result} />
</>;
const Field = ({ title, children }) => <label>{title}{children}</label>;
const RecordId = ({ title, value, onChange, required = true, disabled = false }) => <Field title={title}><input value={value} onChange={onChange} inputMode="numeric" pattern="[1-9][0-9]*" required={required} disabled={disabled} /></Field>;
const Mode = ({ value, onChange, all = false }) => <Field title="Payment mode"><select value={value} onChange={onChange} required>{!value && <option value="">Select mode</option>}{all && <option>All</option>}<option>Test</option><option>Live</option></select></Field>;

function MerchantSettings({ cms, canEdit, settingsVersion = 0, onModeChange }) {
  const toast = useToast();
  const request = useRequest();
  const [loaded, setLoaded] = useState(false);
  const [savedSettings, setSavedSettings] = useState(null);
  const [savedError, setSavedError] = useState('');
  const [subscriptionRequired, setSubscriptionRequired] = useState(false);
  const [confirmedSettings, setConfirmedSettings] = useState(false);
  const [confirmedLiveMode, setConfirmedLiveMode] = useState(false);
  const [connectionMessage, setConnectionMessage] = useState('');
  const readSavedSettings = response => {
    const data = unwrapPaymentData(response);
    const saved = data?.settings ?? data?.merchantSettings ?? data;
    if (!saved || typeof saved !== 'object' || Array.isArray(saved) || saved.success === false || saved.isSuccess === false) throw new Error('Saved merchant settings could not be confirmed.');
    if (cms && typeof saved.exists !== 'boolean') throw new Error('The server did not return whether merchant settings exist.');
    const mode = String(saved.mode ?? '').toLowerCase();
    const normalizedMode = mode === 'live' ? 'Live' : mode === 'test' ? 'Test' : '';
    const modes = saved.modes ?? null;
    const environmentStatus = saved.environmentStatus ?? null;
    return {
      exists: typeof saved.exists === 'boolean' ? saved.exists : Boolean(saved.merchantName),
      merchantName: saved.merchantName ?? '',
      provider: saved.provider ?? '',
      mode: normalizedMode,
      isEnabled: saved.isEnabled === true,
      credentialReference: saved.credentialReference ?? '',
      credentialConfigured: saved.credentialConfigured === true,
      isCredentialVerified: saved.isCredentialVerified === true,
      lastCredentialVerifiedAt: saved.lastCredentialVerifiedAt ?? '',
      credentialVerificationMessage: saved.credentialVerificationMessage ?? '',
      kycStatus: saved.kycStatus ?? '',
      providerMerchantAccountId: saved.providerMerchantAccountId ?? '',
      maskedAppId: saved.maskedAppId ?? '',
      environment: saved.environment ?? environmentStatus?.environment ?? '',
      allowLiveInDevelopment: saved.allowLiveInDevelopment === true || environmentStatus?.allowLiveInDevelopment === true,
      environmentStatus,
      modes,
    };
  };
  const applySavedSettings = (saved, preserveSelectedMode = false) => {
    setSavedSettings(saved);
    setForm(current => ({
      ...current,
      merchantName: saved.merchantName,
      mode: preserveSelectedMode && ['Test', 'Live'].includes(current.mode) ? current.mode : (saved.mode || 'Test'),
      isEnabled: (!preserveSelectedMode || current.mode === saved.mode) ? saved.isEnabled : false,
      credentialReference: saved.credentialReference,
      appId: '',
      secretKey: '',
    }));
    setLoaded(saved.exists);
  };
  useEffect(() => {
    let active = true;
    setSavedSettings(null); setSavedError(''); setSubscriptionRequired(false); setConnectionMessage(''); setConfirmedLiveMode(false);
    Promise.resolve().then(() => cms ? api.fetchCmsMerchantSettings() : api.fetchHospitalMerchantSettings()).then(response => {
      const saved = readSavedSettings(response);
      if (active) applySavedSettings(saved, false);
    }).catch(failure => {
      if (!active) return;
      const genericHttp = !failure?.message || /^Request failed \(\d+\)\.?$/i.test(failure.message);
      setSubscriptionRequired(Boolean(failure?.payload?.subscriptionRequired));
      setSavedError(failure?.status === 403 && genericHttp
        ? 'Your account does not have permission to manage merchant settings. Contact your platform administrator.'
        : failure?.message || 'Saved merchant settings are unavailable. Use Load merchant settings to retry.');
    });
    return () => { active = false; };
  }, [cms]);
  const refreshSavedSettings = async (preserveSelectedMode = false) => {
    try {
      const response = await (cms ? api.fetchCmsMerchantSettings() : api.fetchHospitalMerchantSettings());
      const saved = readSavedSettings(response);
      applySavedSettings(saved, preserveSelectedMode);
      setSavedError('');
      setSubscriptionRequired(false);
      return true;
    } catch (failure) {
      setSavedSettings(null); setLoaded(false);
      setSubscriptionRequired(Boolean(failure?.payload?.subscriptionRequired));
      setSavedError(failure?.message || 'Saved details could not be reloaded. Refresh before submitting again.');
      return false;
    }
  };
  useEffect(() => {
    if (settingsVersion > 0) void refreshSavedSettings(true);
  }, [settingsVersion]);
  const [form, setForm] = useState({ merchantName: '', mode: 'Test', isEnabled: false, credentialReference: '', appId: '', secretKey: '' });
  const selectedMode = ['Test', 'Live'].includes(form.mode) ? form.mode : (savedSettings?.mode || 'Test');
  useEffect(() => {
    onModeChange?.(selectedMode);
  }, [selectedMode, onModeChange]);
  const selectedModeKey = selectedMode.toLowerCase();
  const modeSummary = savedSettings?.modes?.[selectedModeKey] ?? (savedSettings && savedSettings.mode === selectedMode ? {
    mode: selectedMode,
    environmentAllowed: selectedMode === 'Live' ? (savedSettings.environmentStatus?.liveVerificationAllowed ?? true) : (savedSettings.environmentStatus?.testAllowed ?? true),
    credentialConfigured: savedSettings.credentialConfigured,
    isVerified: savedSettings.isCredentialVerified,
    hasPendingRotation: false,
    maskedAppId: savedSettings.maskedAppId,
    maskedSecretKey: savedSettings.credentialConfigured ? '********' : '',
    latestLastVerifiedAt: savedSettings.lastCredentialVerifiedAt,
    latestVerificationMessage: savedSettings.credentialVerificationMessage,
  } : null);
  const selectedEnvAllowed = selectedMode === 'Live'
    ? (modeSummary?.environmentAllowed ?? savedSettings?.environmentStatus?.liveVerificationAllowed ?? true)
    : (modeSummary?.environmentAllowed ?? savedSettings?.environmentStatus?.testAllowed ?? true);
  const selectedConfigured = modeSummary ? Boolean(modeSummary.credentialConfigured) : (savedSettings?.mode === selectedMode && Boolean(savedSettings?.credentialConfigured));
  const selectedVerified = modeSummary ? Boolean(modeSummary.isVerified) : (savedSettings?.mode === selectedMode && Boolean(savedSettings?.isCredentialVerified));
  const selectedPendingRotation = Boolean(modeSummary?.hasPendingRotation);
  const selectedMaskedAppId = modeSummary?.maskedAppId ?? (savedSettings?.mode === selectedMode ? savedSettings?.maskedAppId : '');
  const selectedMaskedSecret = modeSummary?.maskedSecretKey ?? (selectedConfigured ? '********' : '');
  const selectedLastVerifiedAt = modeSummary?.activeLastVerifiedAt ?? modeSummary?.latestLastVerifiedAt ?? (savedSettings?.mode === selectedMode ? savedSettings?.lastCredentialVerifiedAt : '');
  const selectedVerificationMessage = modeSummary?.latestVerificationMessage ?? (savedSettings?.mode === selectedMode ? savedSettings?.credentialVerificationMessage : '');
  const replacingCredentials = Boolean(form.appId.trim() || form.secretKey);
  const isDifferentFromActive = Boolean(savedSettings?.exists && savedSettings?.mode && selectedMode !== savedSettings.mode);
  const blockedByOtherActiveMode = Boolean(savedSettings?.exists && savedSettings?.isEnabled && selectedMode !== savedSettings.mode);
  const canEnable = Boolean(
    savedSettings?.exists &&
    selectedConfigured &&
    selectedVerified &&
    !selectedPendingRotation &&
    selectedEnvAllowed &&
    !blockedByOtherActiveMode &&
    !replacingCredentials
  );
  const enableBlockers = !savedSettings
    ? [savedError || 'Click "Reload merchant settings" to load saved configuration.']
    : !savedSettings.exists
      ? ['Create merchant settings first.']
      : [
      ...(replacingCredentials ? ['Save the newly entered App ID and Secret Key first (new credentials must be verified before enabling).'] : []),
      ...(blockedByOtherActiveMode ? [`Disable currently active ${savedSettings.mode} payments first before switching to ${selectedMode} mode.`] : []),
      ...(!selectedEnvAllowed ? [`${selectedMode} mode is disabled on the backend (Payments:AllowLiveInDevelopment is false).`] : []),
      ...(!selectedConfigured ? [`Save Cashfree App ID and Secret Key for ${selectedMode} mode first.`] : []),
      ...(selectedConfigured && (!selectedVerified || selectedPendingRotation) ? [`Click "Test Connection" below to verify the latest saved ${selectedMode} credentials before changing Status to Enabled.`] : []),
    ];
  const redactSecret = failure => {
    if (!form.secretKey || !failure?.message?.includes(form.secretKey)) return failure;
    return new Error(failure.message.split(form.secretKey).join('[redacted]'));
  };
  const selectMode = nextMode => {
    setConfirmedSettings(false);
    setConfirmedLiveMode(false);
    setConnectionMessage('');
    setForm(current => ({
      ...current,
      mode: nextMode,
      isEnabled: savedSettings?.mode === nextMode ? Boolean(savedSettings?.isEnabled) : false,
      appId: '',
      secretKey: '',
    }));
  };
  const change = event => { setConfirmedSettings(false); setForm(current => ({ ...current, [event.target.name]: event.target.type === 'checkbox' ? event.target.checked : event.target.value })); };
  const load = () => request.run(async () => {
    const response = await (cms ? api.fetchCmsMerchantSettings() : api.fetchHospitalMerchantSettings());
    const data = unwrapPaymentData(response);
    const saved = data?.settings ?? data?.merchantSettings ?? data;
    if (!saved || typeof saved !== 'object' || Array.isArray(saved)) throw new Error('Merchant settings were not returned in a supported format.');
    applySavedSettings(readSavedSettings(response), false); setSavedError(''); setSubscriptionRequired(false);
    setConfirmedSettings(false); setConfirmedLiveMode(false);
    return response;
  });
  const loadCredentials = () => request.run(() => cms ? api.fetchCmsMerchantCredentials() : api.fetchHospitalMerchantCredentials());
  const submitSettings = async (action, body, preserveMode = false) => {
    try {
      const response = await action(body);
      const value = unwrapPaymentData(response);
      if (value?.success === false || value?.isSuccess === false) throw new Error(value.message || 'Merchant settings were not saved.');
      setLoaded(true); setConfirmedSettings(false); setConfirmedLiveMode(false);
      const verified = await refreshSavedSettings(preserveMode);
      toast.success(verified ? 'Payment settings saved successfully.' : 'Payment settings saved. Refresh merchant status to confirm.');
      return { message: value?.message || (verified ? 'Merchant settings saved and confirmed.' : 'Save accepted; reload confirmation is pending.') };
    } catch (failure) { throw redactSecret(failure); }
    finally { setForm(current => ({ ...current, secretKey: '' })); }
  };
  const create = () => request.run(async () => {
    if (!canEdit || !confirmedSettings) throw new Error('Confirm the merchant details before saving.');
    if (savedSettings?.exists) throw new Error('Merchant settings already exist. Use Save merchant settings to update them.');
    const body = cms ? { merchantName: String(form.merchantName || '').trim(), mode: form.mode, appId: String(form.appId || '').trim(), secretKey: String(form.secretKey || '').trim() } : merchantSettingsCreateBody(form);
    if (!['Test', 'Live'].includes(body.mode)) throw new Error('Select Test or Live mode.');
    if (!body.merchantName || !body.appId || !body.secretKey) throw new Error('Enter the merchant name, Cashfree App ID and Secret Key.');
    return submitSettings(cms ? api.createCmsMerchantSettings : api.createHospitalMerchantSettings, body, false);
  });
  const save = event => {
    event.preventDefault();
    request.run(async () => {
      if (!canEdit || !confirmedSettings) throw new Error('Confirm the merchant details before saving.');
      if (!savedSettings?.exists) throw new Error('Merchant settings do not exist yet. Use Create merchant settings first.');
      const nextEnabled = replacingCredentials ? false : Boolean(form.isEnabled && canEnable);
      if (form.mode === 'Live' && nextEnabled && !confirmedLiveMode) {
        throw new Error('Confirm the Live production payment warning before enabling Live mode.');
      }
      const baseBody = cms ? {
        merchantName: String(form.merchantName || '').trim(), mode: form.mode, isEnabled: nextEnabled,
        ...(replacingCredentials ? { appId: form.appId.trim(), secretKey: form.secretKey } : {}),
      } : merchantSettingsBody({ ...form, isEnabled: nextEnabled, ...(replacingCredentials ? {} : { appId: '', secretKey: '' }) });
      const body = (form.mode === 'Live' && nextEnabled) ? { ...baseBody, confirmLiveMode: true } : baseBody;
      if (!body.merchantName) throw new Error('Enter a merchant name.');
      if (!['Test', 'Live'].includes(body.mode)) throw new Error('Select Test or Live mode.');
      if (replacingCredentials && (!form.appId.trim() || !form.secretKey)) throw new Error('Enter both the Cashfree App ID and Secret Key to replace credentials.');
      return submitSettings(cms ? api.saveCmsMerchantSettings : api.saveHospitalMerchantSettings, body, false);
    });
  };
  const saveModeCredentialsOnly = () => request.run(async () => {
    if (!canEdit || !confirmedSettings) throw new Error('Confirm the merchant details before saving credentials.');
    if (!savedSettings?.exists) throw new Error('Create merchant settings first.');
    if (!['Test', 'Live'].includes(selectedMode)) throw new Error('Select Test or Live mode.');
    if (!form.appId.trim() || !form.secretKey) throw new Error(`Enter both the ${selectedMode} Cashfree App ID and Secret Key.`);
    const body = {
      merchantName: String(form.merchantName || savedSettings.merchantName || '').trim(),
      mode: selectedMode,
      isEnabled: false,
      appId: form.appId.trim(),
      secretKey: form.secretKey,
      saveCredentialsOnly: true,
      ...(!cms && form.credentialReference ? { credentialReference: form.credentialReference.trim() } : {}),
    };
    return submitSettings(cms ? api.saveCmsMerchantSettings : api.saveHospitalMerchantSettings, body, true);
  });
  const testConnection = () => request.run(async () => {
    if (!canEdit) throw new Error('You do not have permission to test merchant credentials.');
    if (!savedSettings?.exists) throw new Error('Save merchant settings before testing the connection.');
    const modeToTest = ['Test', 'Live'].includes(selectedMode) ? selectedMode : savedSettings.mode;
    if (!['Test', 'Live'].includes(modeToTest)) throw new Error('Select Test or Live mode before testing.');
    if (modeToTest === 'Live' && !selectedEnvAllowed) {
      throw new Error('Live credential verification is disabled in Development (Payments:AllowLiveInDevelopment is false).');
    }
    const response = await api.testMerchantConnection(cms, { mode: modeToTest });
    const value = unwrapPaymentData(response);
    if (value?.isVerified !== true) throw new Error(value?.message || 'Cashfree credentials could not be verified.');
    const refreshed = await refreshSavedSettings(true);
    const message = value.message || `${modeToTest} Cashfree credentials verified.`;
    setConnectionMessage(refreshed ? message : `${message} Refresh merchant status to confirm.`);
    toast.success(`${modeToTest} Cashfree credentials verified.`);
    return { records: [{ mode: modeToTest, isVerified: value.isVerified, message }] };
  });
  const remove = () => request.run(async () => {
    if (!window.confirm('Delete saved merchant settings and credentials?')) throw new Error('Deletion cancelled.');
    const response = await (cms ? api.deleteCmsMerchantSettings() : api.deleteHospitalMerchantSettings());
    setLoaded(false); setSavedSettings(null); setSavedError(''); setConfirmedSettings(false); setConfirmedLiveMode(false); setConnectionMessage('');
    setForm(current => ({ ...current, isEnabled: false, credentialReference: '', appId: '', secretKey: '' }));
    return response;
  });
  return <>
    {<section className="payment-method-setup-form" aria-label="Saved merchant payment settings">
      <h3>Saved merchant payment settings</h3>
      {savedSettings?.environmentStatus && (
        <p className="payment-api-muted">
          Backend runtime: <strong>{savedSettings.environment || 'Development'}</strong> · Test gateway: {savedSettings.environmentStatus.testAllowed ? 'Allowed' : 'Blocked'} · Live gateway: {savedSettings.environmentStatus.liveVerificationAllowed ? 'Allowed' : 'Disabled (Payments:AllowLiveInDevelopment is false)'}
        </p>
      )}
      {savedSettings && <dl>
        <dt>Merchant</dt><dd>{savedSettings.merchantName || 'Not configured'}</dd>
        <dt>Gateway</dt><dd>{savedSettings.provider || 'Not available'}</dd>
        <dt>Active Gateway Mode</dt><dd>{savedSettings.mode || 'Not available'}</dd>
        <dt>Selected Mode View</dt><dd>{selectedMode}</dd>
        <dt>Credentials</dt><dd>{selectedConfigured ? 'Configured' : 'Not Configured'}</dd>
        <dt>Masked App ID</dt><dd>{selectedMaskedAppId || 'Not available'}</dd>
        <dt>Masked Secret Key</dt><dd>{selectedMaskedSecret || 'Not set'}</dd>
        <dt>Credential verification</dt><dd>{selectedVerified ? 'Verified' : selectedPendingRotation ? 'Pending verification' : 'Not Verified'}</dd>
        <dt>Payments</dt><dd>{savedSettings.isEnabled ? `${savedSettings.mode || selectedMode} Enabled` : 'Disabled'}</dd>
        <dt>Last verified</dt><dd>{formatUtcDateTimeIST(selectedLastVerifiedAt, 'Not available')}</dd>
        <dt>Verification message</dt><dd>{selectedVerificationMessage || 'Not available'}</dd>
        <dt>KYC status (optional)</dt><dd>{savedSettings.kycStatus || 'Not available'}</dd>
        {!cms && savedSettings.credentialReference && <><dt>Credential reference</dt><dd>{savedSettings.credentialReference}</dd></>}
      </dl>}
      {savedError && <p>{savedError}</p>}
    </section>}
    {<details open className="payment-method-setup-form"><summary>Cashfree merchant configuration</summary>
      <div className="payment-workspace-tabs" role="tablist" aria-label="Cashfree mode selector">
        <button type="button" role="tab" aria-selected={selectedMode === 'Test'} aria-pressed={selectedMode === 'Test'} onClick={() => selectMode('Test')}>Test (Sandbox)</button>
        <button type="button" role="tab" aria-selected={selectedMode === 'Live'} aria-pressed={selectedMode === 'Live'} onClick={() => selectMode('Live')}>Live (Production)</button>
      </div>
      {selectedMode === 'Live' && !selectedEnvAllowed && (
        <div role="note" className="payment-workspace-card">
          <strong>Development Live Guard Active:</strong> <code>Payments:AllowLiveInDevelopment</code> is currently disabled on the backend. You can review stored Live metadata here, while Live verification and Live payments remain blocked until an administrator explicitly enables Development Live verification.
        </div>
      )}
      {selectedMode === 'Live' && selectedEnvAllowed && (
        <div role="note" className="payment-workspace-card">
          <strong>Live Mode Warning:</strong> Live mode connects to Cashfree Production (<code>https://api.cashfree.com/pg/</code>) and processes real-money payments. Verify Live credentials via Test Connection before enabling Live payments (Merchant KYC and onboarding below is optional).
        </div>
      )}
      <p>Select Test or Live above to view, save, and verify credentials independently for that environment. Secret fields are never pre-filled or displayed; leave them empty when changing only merchant status.</p>
      <button type="button" onClick={load} disabled={request.busy}>Load merchant settings</button>
      <button type="button" onClick={loadCredentials} disabled={request.busy}>Load credential status</button>
    <form autoComplete="off" onSubmit={save}>
      <fieldset disabled={!canEdit || request.busy}>
        <div className="payment-api-grid">
          <Field title="Merchant Name"><input name="merchantName" value={form.merchantName} onChange={change} maxLength={150} autoComplete="off" required /></Field>
          <Mode value={form.mode} onChange={event => selectMode(event.target.value)} />
          {!cms && <Field title="Credential reference (optional)"><input name="credentialReference" value={form.credentialReference} onChange={change} maxLength={200} /></Field>}
          <Field title="Cashfree App ID"><input name="cashfree-app-id" value={form.appId} onChange={event => { setConfirmedSettings(false); setForm(current => ({ ...current, appId: event.target.value })); }} maxLength={200} autoComplete="off" placeholder={selectedMaskedAppId || 'Enter App ID to save or rotate'} /></Field>
          <Field title="Cashfree Secret Key"><input name="cashfree-secret-key" type="password" value={form.secretKey} onChange={event => { setConfirmedSettings(false); setForm(current => ({ ...current, secretKey: event.target.value })); }} autoComplete="new-password" placeholder={selectedMaskedSecret || 'Enter Secret Key to save or rotate'} /></Field>
        </div>
        <Field title="Status"><select name="isEnabled" value={form.isEnabled && canEnable ? 'Enabled' : 'Disabled'} onChange={event => { setConfirmedSettings(false); setConfirmedLiveMode(false); setForm(current => ({ ...current, isEnabled: event.target.value === 'Enabled' })); }}><option value="Disabled">Disabled</option><option value="Enabled" disabled={!canEnable}>Enabled</option></select></Field>
        {!canEnable && enableBlockers.length > 0 && (
          <p role="note" className="payment-api-muted">To enable {selectedMode} payments: {enableBlockers.join(' ')}</p>
        )}
        {selectedMode === 'Live' && form.isEnabled && canEnable && (
          <label className="payment-api-check"><input type="checkbox" checked={confirmedLiveMode} onChange={event => setConfirmedLiveMode(event.target.checked)} />I confirm enabling Live mode for real-money transactions</label>
        )}
        <label className="payment-api-check"><input type="checkbox" checked={confirmedSettings} onChange={event => setConfirmedSettings(event.target.checked)} />I confirm these merchant payment details</label>
        <div className="payment-api-actions">
          {savedSettings?.exists === false ? (
            <button type="button" disabled={!canEdit || request.busy || !confirmedSettings} onClick={create}>Create merchant settings</button>
          ) : savedSettings?.exists === true ? (
            <button type="submit" disabled={!canEdit || request.busy || !loaded || !confirmedSettings}>Save merchant settings</button>
          ) : (
            <>
              <button type="button" disabled={request.busy} onClick={load}>Reload merchant settings</button>
              {savedError && <p role="alert">{savedError}{subscriptionRequired ? ' Complete your clinic subscription payment on the Subscription page first.' : ''}</p>}
            </>
          )}
          {savedSettings?.exists === true && replacingCredentials && (
            <button type="button" disabled={!canEdit || request.busy || !confirmedSettings || !form.appId.trim() || !form.secretKey} onClick={saveModeCredentialsOnly}>
              {isDifferentFromActive ? `Save ${selectedMode} credentials (keep ${savedSettings.mode} active)` : `Save ${selectedMode} credentials`}
            </button>
          )}
        </div>
      </fieldset>
    </form>
    <div>
      <h3>Verify saved credentials ({selectedMode})</h3><p>Automatically verify the latest saved {selectedMode} Cashfree credentials against Cashfree {selectedMode === 'Live' ? 'Production' : 'Sandbox'}.</p>
      {connectionMessage && <p role="status">{connectionMessage}</p>}
      <button disabled={!canEdit || request.busy || !savedSettings?.exists || !selectedConfigured || (selectedMode === 'Live' && !selectedEnvAllowed)} type="button" onClick={() => { setConnectionMessage(''); testConnection(); }}>{request.busy ? 'Testing connection...' : 'Test Connection'}</button>
    </div>
    <button type="button" disabled={!canEdit || !loaded || request.busy} onClick={remove}>Delete merchant settings</button>
    </details>}
    <RequestStatus request={request} />
  </>;
}

function Onboarding({ cms, canEdit, selectedMode = 'Test', onUpdated }) {
  const request = useRequest();
  const [hospitalId, setHospitalId] = useState('');
  const [adminId, setAdminId] = useState('');
  const [target, setTarget] = useState(cms ? 'cms' : 'hospital');
  const [review, setReview] = useState({ status: 'Approved', providerMerchantAccountId: '', notes: '' });
  const [confirmed, setConfirmed] = useState(false);
  useEffect(() => {
    setTarget(cms ? 'cms' : 'hospital');
  }, [cms]);
  return <details><summary>Merchant KYC and onboarding (optional)</summary>
    <div className="payment-api-actions">
      <button type="button" disabled={request.busy} onClick={() => request.run(() => cms ? api.fetchCmsOnboarding() : api.fetchHospitalOnboarding())}>View onboarding status</button>
      {cms && <>
        <button type="button" disabled={!canEdit || request.busy} onClick={() => request.run(async () => {
          const response = await api.submitCmsOnboarding();
          onUpdated?.();
          return response;
        })}>Submit CMS Owner profile</button>
        <button type="button" disabled={request.busy} onClick={() => request.run(api.fetchHospitalOnboardingReviews)}>Load hospital onboarding</button>
        <button type="button" disabled={request.busy} onClick={() => request.run(api.fetchAdminOnboarding)}>Load Admin onboarding</button>
      </>}
    </div>
    {!cms ? <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      if (!confirmed) throw new Error('Confirm submission of the merchant profile.');
      const response = await api.submitHospitalOnboarding();
      setConfirmed(false);
      onUpdated?.();
      return response;
    }); }}><fieldset disabled={!canEdit || request.busy}>
      <label className="payment-api-check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} required />Submit the saved hospital merchant profile for review</label>
      <button type="submit">Submit merchant profile</button>
    </fieldset></form> : <>
      <form onSubmit={event => { event.preventDefault(); request.run(() => api.fetchAdminOnboardingDetails(positiveRecordId(adminId, 'Admin ID'))); }}>
        <div className="payment-api-grid"><RecordId title="Admin ID" value={adminId} onChange={event => setAdminId(event.target.value)} /></div>
        <button type="submit" disabled={request.busy}>View Admin purchase history</button>
      </form>
      <form onSubmit={event => { event.preventDefault(); request.run(async () => {
        if (!confirmed) throw new Error('Confirm the merchant review result.');
        const body = { ...review, providerMerchantAccountId: review.providerMerchantAccountId.trim() || null, notes: review.notes.trim() || null, ...(['Test', 'Live'].includes(selectedMode) ? { mode: selectedMode } : {}) };
        const response = await (target === 'cms' ? api.reviewCmsOnboarding(body) : api.reviewHospitalOnboarding(positiveRecordId(hospitalId, 'Hospital ID'), body));
        setConfirmed(false);
        onUpdated?.();
        return response;
      }); }}><fieldset disabled={!canEdit || request.busy}>
        <div className="payment-api-grid">
          <Field title="Review merchant"><select value={target} onChange={event => { setTarget(event.target.value); setConfirmed(false); }}><option value="hospital">Hospital</option><option value="cms">CMS Owner</option></select></Field>
          {target === 'hospital' && <RecordId title="Hospital ID" value={hospitalId} onChange={event => { setHospitalId(event.target.value); setConfirmed(false); }} />}
          <Field title="Review result"><select value={review.status} onChange={event => { setReview(current => ({ ...current, status: event.target.value })); setConfirmed(false); }}><option>Approved</option><option>Submitted</option><option>UnderReview</option><option>Rejected</option><option>NotStarted</option></select></Field>
          <Field title="Cashfree merchant account ID"><input value={review.providerMerchantAccountId} onChange={event => setReview(current => ({ ...current, providerMerchantAccountId: event.target.value }))} /></Field>
          <Field title="Review notes"><textarea value={review.notes} onChange={event => setReview(current => ({ ...current, notes: event.target.value }))} /></Field>
        </div>
        <label className="payment-api-check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} required />Confirm this merchant review result</label>
        <button type="submit">Save onboarding review</button>
      </fieldset></form>
    </>}
    <RequestStatus request={request} />
  </details>;
}

function Refunds({ cms, canEdit }) {
  const request = useRequest();
  const [recordId, setRecordId] = useState('');
  const [amount, setAmount] = useState('');
  const [reason, setReason] = useState('');
  const [refundId, setRefundId] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [submitted, setSubmitted] = useState(false);
  const [reconciled, setReconciled] = useState(false);
  const key = useRef('');
  const refundLock = useRef(false);
  return <details><summary>Payment refunds</summary>
    <p>Enter the paid {cms ? 'subscription purchase' : 'hospital transaction'} ID and the amount in rupees. Reconcile an existing refund if its outcome is pending or uncertain.</p>
    <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      if (!confirmed) throw new Error('Confirm the refund amount and record before submitting.');
      if (refundLock.current) throw new Error('This refund was already submitted. Reconcile its status before starting another refund.');
      const id = positiveRecordId(recordId, cms ? 'Purchase ID' : 'Transaction ID');
      const body = { amount: paymentAmount(amount), reason: reason.trim() || null };
      if (cms) { key.current ||= crypto.randomUUID(); body.idempotencyKey = key.current; }
      refundLock.current = true;
      setSubmitted(true); setReconciled(false);
      const response = await (cms ? api.createCmsRefund(id, body) : api.createHospitalRefund(id, body));
      const data = unwrapPaymentData(response);
      const idReturned = data?.refundId ?? data?.refund?.refundId ?? data?.refund?.id;
      if (idReturned != null) setRefundId(String(idReturned));
      return response;
    }); }}>
      <fieldset disabled={!canEdit || request.busy || submitted}>
        <div className="payment-api-grid">
          <RecordId title={cms ? 'Purchase ID' : 'Transaction ID'} value={recordId} onChange={event => { setRecordId(event.target.value); setConfirmed(false); }} />
          <Field title="Refund amount (₹)"><input type="number" value={amount} onChange={event => { setAmount(event.target.value); setConfirmed(false); }} min="0.01" step="0.01" required /></Field>
          <Field title="Refund reason"><textarea value={reason} onChange={event => setReason(event.target.value)} /></Field>
        </div>
        <label className="payment-api-check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} required />I confirm a refund of ₹{amount || '0'} for {cms ? 'purchase' : 'transaction'} {recordId || '—'}</label>
        <button type="submit">Submit refund</button>
      </fieldset>
    </form>
    <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      const id = positiveRecordId(refundId, 'Refund ID');
      const response = await (cms ? api.reconcileCmsRefund(id) : api.reconcileHospitalRefund(id));
      const data = unwrapPaymentData(response);
      const state = String(data?.refundStatus ?? data?.status ?? data?.refund?.status ?? '').toLowerCase();
      setReconciled(['processed', 'completed', 'succeeded', 'success', 'failed', 'cancelled', 'canceled'].includes(state));
      return response;
    }); }}><fieldset disabled={!canEdit || request.busy}>
      <div className="payment-api-grid"><RecordId title="Existing refund ID" value={refundId} onChange={event => { setRefundId(event.target.value); setReconciled(false); }} /></div>
      <button type="submit">Reconcile existing refund</button>
      {submitted && <p role="status">A refund request was submitted. Do not submit it again; reconcile the existing refund status.</p>}
      {submitted && <button type="button" disabled={!reconciled} onClick={() => {
        refundLock.current = false; key.current = ''; setSubmitted(false); setReconciled(false); setRecordId(''); setAmount(''); setReason(''); setRefundId(''); setConfirmed(false);
      }}>Start another refund after reconciliation</button>}
    </fieldset></form>
    <RequestStatus request={request} />
  </details>;
}

function SettlementsAndReports({ cms, canEdit, initialOpen = false }) {
  const request = useRequest();
  const [filters, setFilters] = useState({ from: '', to: '', mode: 'Test' });
  const [rows, setRows] = useState([]);
  const [settlementPage, setSettlementPage] = useState(1);
  const [settlementId, setSettlementId] = useState('');
  const [imported, setImported] = useState(false);
  const [confirmed, setConfirmed] = useState(false);
  const submittedImports = useRef(new Set());
  const readFile = event => {
    const file = event.target.files?.[0];
    setRows([]); setImported(false); setConfirmed(false);
    if (!file) return;
    request.run(async () => {
      if (file.size > 5 * 1024 * 1024) throw new Error('Choose a settlement file smaller than 5 MB.');
      if (!/\.(csv|xlsx)$/i.test(file.name)) throw new Error('Choose a CSV or XLSX settlement file.');
      const XLSX = await import('xlsx');
      const book = XLSX.read(await file.arrayBuffer(), { type: 'array', cellDates: true });
      const parsed = XLSX.utils.sheet_to_json(book.Sheets[book.SheetNames[0]], { defval: '' });
      const validated = validateSettlementRows(parsed, cms);
      if (submittedImports.current.has(JSON.stringify(validated))) throw new Error('These settlement rows were already submitted. Check the report before importing them again.');
      setRows(validated);
      return { message: `${validated.length} settlement rows validated. Confirm before importing.` };
    });
  };
  const template = () => {
    const headers = [...(cms ? ['purchaseId', 'mode'] : []), 'gatewayPaymentId', 'settlementId', 'grossAmount', 'feeAmount', 'taxAmount', 'settledAt'];
    const url = URL.createObjectURL(new Blob([headers.join(',') + '\r\n'], { type: 'text/csv' }));
    const anchor = document.createElement('a'); anchor.href = url; anchor.download = 'settlement-import-template.csv'; anchor.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  };
  return <details open={initialOpen}><summary>{initialOpen ? 'All payment transactions' : 'Payment reports and settlements'}</summary>
    {initialOpen && <p>Transaction rows come from the hospital payment report. Use the CSV export to download the full report. If the API returns totals only, a transaction-list endpoint is needed to show every payment here.</p>}
    <div className="payment-api-grid">
      <Field title="From date"><input type="date" value={filters.from} onChange={event => setFilters(current => ({ ...current, from: event.target.value }))} /></Field>
      <Field title="To date"><input type="date" value={filters.to} onChange={event => setFilters(current => ({ ...current, to: event.target.value }))} /></Field>
      <Mode all value={filters.mode} onChange={event => setFilters(current => ({ ...current, mode: event.target.value }))} />
    </div>
    <div className="payment-api-actions">
      <button type="button" disabled={request.busy} onClick={() => request.run(() => cms ? api.fetchCmsPaymentRevenue(paymentDateQuery(filters)) : api.fetchHospitalPaymentRevenue(paymentDateQuery(filters)))}>{initialOpen ? 'Load all payment transactions' : 'Load payment revenue report'}</button>
      {!cms && <button type="button" disabled={request.busy} onClick={() => request.run(async () => {
        const result = await api.exportHospitalPaymentReport({ ...paymentDateQuery(filters), format: 'csv' });
        const url = URL.createObjectURL(result.blob);
        const anchor = document.createElement('a');
        anchor.href = url;
        anchor.download = 'hospital-payment-report.csv';
        anchor.click();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        return { message: 'Hospital payment report downloaded.' };
      })}>Export hospital payment report (CSV)</button>}
      {<button type="button" disabled={!canEdit || request.busy || (cms && filters.mode !== 'Live')} onClick={() => request.run(() => cms ? api.syncCmsSettlements(paymentDateQuery(filters)) : api.syncHospitalSettlements(paymentDateQuery(filters, false)))}>Sync settlement payouts</button>}
    </div>
    <section className="payment-workspace-card"><h3>Settlement records</h3><div className="payment-api-grid"><Field title="Settlement page"><input type="number" min="1" value={settlementPage} onChange={event => setSettlementPage(Math.max(1, Number(event.target.value)))} /></Field><RecordId title="Settlement record ID" value={settlementId} onChange={event => setSettlementId(event.target.value)} required={false} /></div><div className="payment-api-actions"><button disabled={request.busy} onClick={() => request.run(() => (cms ? api.fetchCmsSettlements : api.fetchHospitalReconciliationSettlements)({ ...(filters.mode === 'All' ? {} : { mode: filters.mode }), page: settlementPage, pageSize: 25 }))}>Load settlement records</button><button disabled={!canEdit || request.busy || !settlementId} onClick={() => request.run(() => (cms ? api.reconcileCmsSettlement : api.reconcileHospitalSettlement)(positiveRecordId(settlementId, 'Settlement record ID')))}>Compare Cashfree settlement evidence</button></div></section>
    {!initialOpen && !cms && <><p className="payment-api-muted">Hospital payout sync uses the saved merchant mode. CMS payout sync requires Live mode. Report dates include the full selected days.</p>
    <button type="button" onClick={template}>Download settlement import template</button>
    <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      if (!confirmed) throw new Error('Confirm the settlement rows before importing.');
      const validated = validateSettlementRows(rows, cms);
      if (imported) throw new Error('These rows were already submitted. Refresh the report before importing again.');
      const identity = JSON.stringify(validated);
      if (submittedImports.current.has(identity)) throw new Error('These settlement rows were already submitted. Check the report before importing again.');
      submittedImports.current.add(identity);
      setImported(true);
      return cms ? api.reconcileCmsSettlements(validated) : api.reconcileHospitalSettlements(validated);
    }); }}><fieldset disabled={!canEdit || request.busy}>
      <div className="payment-api-grid"><Field title="Settlement rows (CSV or XLSX)"><input disabled={cms} type="file" accept=".csv,.xlsx" onChange={readFile} /></Field></div>
      <p>{rows.length} validated rows</p>
      <label className="payment-api-check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} required />Confirm these settlement rows for reconciliation</label>
      <button type="submit" disabled={cms || !rows.length || imported}>Import and reconcile settlements</button>
    </fieldset></form>
    </>}
    <RequestStatus request={request} />
  </details>;
}

function HospitalPaymentTools({ canEdit }) {
  const request = useRequest();
  const [recordId, setRecordId] = useState('');
  const [billingId, setBillingId] = useState('');
  const [amount, setAmount] = useState('');
  const [token, setToken] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [billOverview, setBillOverview] = useState(null);
  const [overviewBusy, setOverviewBusy] = useState(false);
  const [overviewError, setOverviewError] = useState('');
  const keys = useRef({});
  const collectionKey = kind => { const fingerprint = kind + ':' + billingId + ':' + (amount || 'full'); return keys.current[fingerprint] ||= crypto.randomUUID(); };
  const resetCollectionKey = kind => { delete keys.current[kind + ':' + billingId + ':' + (amount || 'full')]; };
  const amountValue = () => paymentAmount(amount);
  const optionalAmountValue = () => (String(amount || '').trim() ? paymentAmount(amount) : undefined);
  const billingRecordId = () => Number(positiveRecordId(billingId, 'Billing ID'));
  const loadBillOverview = async (targetId, { silent = false } = {}) => {
    const parsed = Number(positiveRecordId(targetId, 'Billing ID'));
    if (!silent) { setOverviewBusy(true); setOverviewError(''); }
    try {
      const response = await api.fetchHospitalBillingOrders(parsed);
      const data = unwrapPaymentData(response);
      if (data && typeof data === 'object') setBillOverview({ billingId: parsed, ...data });
      return data;
    } catch (failure) {
      if (!silent) setOverviewError(failure?.message || 'Unable to load invoice reservations.');
      return null;
    } finally {
      if (!silent) setOverviewBusy(false);
    }
  };
  const createCollection = (kind, call) => request.run(async () => {
    if (!confirmed) throw new Error('Confirm the bill and amount first.');
    const targetBillId = billingRecordId();
    try {
      const response = await call(collectionKey(kind), targetBillId);
      const created = unwrapPaymentData(response);
      if (kind === 'link' && created?.paymentLinkId) setRecordId(String(created.paymentLinkId));
      if (billOverview?.billingId === targetBillId) void loadBillOverview(targetBillId, { silent: true });
      return response;
    } catch (failure) {
      if (failure?.status !== 502) resetCollectionKey(kind);
      if (failure?.status === 409) void loadBillOverview(targetBillId, { silent: true });
      throw failure;
    }
  });
  const reconcileLinkRecord = targetId => request.run(async () => {
    const id = positiveRecordId(targetId, 'Payment link ID');
    const response = await api.reconcileHospitalPaymentLink(id);
    if (unwrapPaymentData(response)?.reservationReleased) keys.current = {};
    if (billOverview?.billingId) await loadBillOverview(billOverview.billingId, { silent: true });
    return response;
  });
  const revokeLinkRecord = targetId => request.run(async () => {
    if (!window.confirm('Revoke this payment link?')) throw new Error('Revocation cancelled.');
    const id = positiveRecordId(targetId, 'Payment link ID');
    const response = await api.revokeHospitalPaymentLink(id);
    keys.current = {};
    if (billOverview?.billingId) await loadBillOverview(billOverview.billingId, { silent: true });
    return response;
  });
  const activeOrders = billOverview?.orders || [];
  const activeLinks = billOverview?.paymentLinks || [];
  return <details open><summary>QR codes, payment links, and public status</summary>
    <p>Create a bill specific QR request using the entered amount, or a payment link from the saved bill (leave amount empty for the full unreserved balance). Payment links can be revoked; public tokens only retrieve payment details and status.</p>
    <div className="payment-api-grid">
      <RecordId title="Billing ID" value={billingId} onChange={event => { setBillingId(event.target.value); setConfirmed(false); setBillOverview(null); setOverviewError(''); }} />
      <Field title="QR or link amount (₹)"><input type="number" min="0.01" step="0.01" value={amount} onChange={event => { setAmount(event.target.value); setConfirmed(false); }} /></Field>
    </div>
    <label className="payment-api-check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} />Confirm bill and amount before creating a payment request</label>
    <div className="payment-api-actions">
      <button type="button" disabled={!canEdit || request.busy} onClick={() => createCollection('qr', (key, id) => api.createHospitalQr({ billingId: id, amount: amountValue(), idempotencyKey: key }))}>Create Cashfree QR</button>
      <button type="button" disabled={!canEdit || request.busy} onClick={() => createCollection('link', (key, id) => { const entered = optionalAmountValue(); return api.createHospitalPaymentLink({ billingId: id, ...(entered != null ? { amount: entered } : {}), idempotencyKey: key }); })}>Create payment link</button>
      <button type="button" disabled={request.busy || overviewBusy || !billingId.trim()} onClick={() => loadBillOverview(billingId)}>Check bill reservations</button>
    </div>
    {overviewBusy && <p role="status">Loading invoice reservations...</p>}
    {overviewError && <p role="alert">{overviewError}</p>}
    {billOverview && <section className="payment-workspace-card" aria-label="Invoice reservations">
      <h3>Invoice #{billOverview.billingId} reservation summary</h3>
      <dl>
        <dt>Total</dt><dd>{rupee(billOverview.totalAmount)}</dd>
        <dt>Paid</dt><dd>{rupee(billOverview.paidAmount)}</dd>
        <dt>Outstanding</dt><dd>{rupee(billOverview.outstandingAmount)}</dd>
        <dt>Reserved orders</dt><dd>{rupee(billOverview.reservedOrderAmount)}</dd>
        <dt>Reserved QRs</dt><dd>{rupee(billOverview.reservedQrAmount)}</dd>
        <dt>Reserved payment links</dt><dd>{rupee(billOverview.reservedPaymentLinkAmount)}</dd>
        <dt>Available balance</dt><dd><strong>{rupee(billOverview.availableAmount)}</strong></dd>
      </dl>
      {activeOrders.length > 0 && <>
        <p>Active or pending orders reserving balance on this invoice:</p>
        <div className="payment-api-results"><table><thead><tr><th>Type</th><th>Amount</th><th>Status</th><th>Order reference</th><th>Expires</th><th>Actions</th></tr></thead><tbody>
          {activeOrders.map(item => <tr key={item.localOrderId}>
            <td>{item.isQrOrder ? 'UPI QR' : 'Cashfree Checkout'}</td>
            <td>{rupee(item.amount)}</td>
            <td>{item.status}{item.isExpired ? ' (Expired locally)' : ''}</td>
            <td>{item.gatewayOrderId || item.localOrderId}</td>
            <td>{item.expiresAt ? formatUtcDateTimeIST(item.expiresAt) : '—'}</td>
            <td><div className="payment-api-actions">
              {item.canVerify && <button type="button" disabled={request.busy} onClick={() => request.run(async () => {
                try {
                  const res = await (item.isQrOrder ? api.reconcileHospitalQrOrder(item.localOrderId, { waitForPayment: true }) : api.verifyHospitalPayment({ localOrderId: item.localOrderId }));
                  await loadBillOverview(billOverview.billingId, { silent: true });
                  return res;
                } catch (failure) {
                  if (failure?.status === 409 && failure?.payload?.status === 'AwaitingPayment') {
                    await loadBillOverview(billOverview.billingId, { silent: true });
                    return failure?.payload?.message
                      ? failure.payload
                      : { message: 'No completed payment found at Cashfree yet. Cancel the unpaid order to release its reserved balance.' };
                  }
                  throw failure;
                }
              })}>Check Cashfree status</button>}
              {(item.canCancel ?? item.canCancelOrder) && <button type="button" disabled={!canEdit || request.busy} onClick={() => request.run(async () => {
                if (!window.confirm('Cancel this unpaid payment order and release its reserved invoice balance?')) throw new Error('Order cancellation aborted.');
                const res = await api.cancelHospitalPaymentOrder(item.localOrderId);
                if (unwrapPaymentData(res)?.reservationReleased) keys.current = {};
                await loadBillOverview(billOverview.billingId, { silent: true });
                return res;
              })}>Cancel unpaid order</button>}
            </div></td>
          </tr>)}
        </tbody></table></div>
      </>}
      {activeLinks.length > 0 && <>
        <p>Active or unreconciled payment links on this invoice:</p>
        <div className="payment-api-results"><table><thead><tr><th>Link ID</th><th>Amount</th><th>Status</th><th>Expires</th><th>Link URL</th><th>Actions</th></tr></thead><tbody>
          {activeLinks.map(item => <tr key={item.paymentLinkId}>
            <td>{item.paymentLinkId}</td>
            <td>{rupee(item.amount)}</td>
            <td>{item.status}{item.gatewayStatus ? ` (${item.gatewayStatus})` : ''}</td>
            <td>{item.expiresAtUtc ? formatUtcDateTimeIST(item.expiresAtUtc) : '—'}</td>
            <td>{item.paymentLinkUrl ? <a href={item.paymentLinkUrl} target="_blank" rel="noopener noreferrer">Open payment resource</a> : '—'}</td>
            <td><div className="payment-api-actions">
              <button type="button" disabled={request.busy} onClick={() => setRecordId(String(item.paymentLinkId))}>Select ID</button>
              {item.canReconcile && <button type="button" disabled={!canEdit || request.busy} onClick={() => reconcileLinkRecord(item.paymentLinkId)}>Reconcile</button>}
              {item.canRevoke && <button type="button" disabled={!canEdit || request.busy} onClick={() => revokeLinkRecord(item.paymentLinkId)}>Revoke</button>}
            </div></td>
          </tr>)}
        </tbody></table></div>
      </>}
    </section>}
    <div className="payment-api-grid"><RecordId title="QR ID, local order ID or payment link ID" value={recordId} onChange={event => setRecordId(event.target.value)} /></div>
    <div className="payment-api-actions">
      <button type="button" disabled={request.busy} onClick={() => request.run(() => api.fetchHospitalQr(positiveRecordId(recordId, 'QR ID')))}>Get historical QR details</button>
      <button type="button" disabled={request.busy || !recordId} onClick={() => request.run(() => api.fetchHospitalQrOrder(positiveRecordId(recordId, 'Local order ID')))}>Check QR order status</button>
      <button type="button" disabled={!canEdit || request.busy || !recordId} onClick={() => request.run(() => api.reconcileHospitalQrOrder(positiveRecordId(recordId, 'Local order ID')))}>Reconcile QR payment</button>
      <button type="button" disabled={request.busy || !recordId} onClick={() => request.run(() => api.fetchHospitalPaymentLink(positiveRecordId(recordId, 'Payment link ID')))}>View payment link</button>
      <button type="button" disabled={!canEdit || request.busy || !recordId} onClick={() => reconcileLinkRecord(recordId)}>Reconcile payment link</button>
      <button type="button" disabled={!canEdit || request.busy} onClick={() => revokeLinkRecord(recordId)}>Revoke payment link</button>
    </div>
    <div className="payment-api-grid"><Field title="Public payment token"><input value={token} onChange={event => setToken(event.target.value)} required /></Field></div>
    <div className="payment-api-actions">
      <button type="button" disabled={request.busy || !token.trim()} onClick={() => request.run(() => api.fetchPublicHospitalPayment(token.trim()))}>View public payment</button>
      <button type="button" disabled={request.busy || !token.trim()} onClick={() => request.run(() => api.fetchPublicHospitalPaymentStatus(token.trim()))}>Check public payment status</button>
    </div>
    <RequestStatus request={request} />
  </details>;
}

function HospitalReconciliation({ canEdit }) {
  const request = useRequest();
  const [settlementId, setSettlementId] = useState('');
  const [paymentId, setPaymentId] = useState('');
  const [paymentType, setPaymentType] = useState('Order');
  const [token, setToken] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  return <details open><summary>Settlement reconciliation and payment recovery</summary>
    <p>Review reconciliation status and payment evidence. Recovery checks Cashfree before recording any verified payment.</p>
    <div className="payment-api-actions">
      <button type="button" disabled={request.busy} onClick={() => request.run(api.fetchHospitalRecoverySummary)}>Load recovery summary</button>
      <button type="button" disabled={request.busy} onClick={() => request.run(api.fetchHospitalReconciliationSummary)}>Load reconciliation summary</button>
      <button type="button" disabled={request.busy} onClick={() => request.run(() => api.fetchHospitalReconciliationHistory(50))}>Load recent recovery history</button>
      <button type="button" disabled={request.busy} onClick={() => request.run(api.fetchHospitalReconciliationCandidates)}>Load recovery candidates</button>
      <button type="button" disabled={!canEdit || request.busy} onClick={() => request.run(async () => { if (!window.confirm('Discover eligible payments and attempt gateway-verified recovery?')) throw new Error('Recovery cancelled.'); return api.runHospitalDiscoveredReconciliation(); })}>Run discovered recovery batch</button>
    </div>
    <div className="payment-api-grid">
      <Field title="Settlement mode"><select value={token} onChange={event => setToken(event.target.value)}><option value="">All statuses</option><option>Test</option><option>Live</option></select></Field>
    </div>
    <button type="button" disabled={request.busy} onClick={() => request.run(() => api.fetchHospitalReconciliationSettlements(token ? { mode: token } : {}))}>List settlements</button>
    <div className="payment-api-grid"><RecordId title="Settlement ID" value={settlementId} onChange={event => { setSettlementId(event.target.value); setConfirmed(false); }} /></div>
    <div className="payment-api-actions">
    </div>
    <label className="payment-api-check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} />I reviewed this settlement and want to request gateway reconciliation</label>
    <button type="button" disabled={!canEdit || request.busy || !confirmed} onClick={() => request.run(async () => { const response = await api.reconcileHospitalSettlement(positiveRecordId(settlementId, 'Settlement ID')); setConfirmed(false); return response; })}>Reconcile this settlement</button>
    <form onSubmit={event => { event.preventDefault(); request.run(() => api.runHospitalPaymentReconciliation({ paymentType, ...(paymentType === 'Order' ? { localOrderId: positiveRecordId(paymentId, 'Local order ID') } : { qrId: positiveRecordId(paymentId, 'QR ID') }) })); }}>
      <div className="payment-api-grid"><Field title="Recovery record type"><select value={paymentType} onChange={event => setPaymentType(event.target.value)}><option>Order</option><option>QR</option></select></Field><RecordId title={paymentType === 'Order' ? 'Local order ID' : 'QR ID'} value={paymentId} onChange={event => setPaymentId(event.target.value)} /></div>
      <button type="submit" disabled={!canEdit || request.busy}>Recover one payment after gateway verification</button>
    </form>
    <form onSubmit={event => { event.preventDefault(); request.run(() => api.runHospitalPaymentReconciliationBatch([{ paymentType, ...(paymentType === 'Order' ? { localOrderId: positiveRecordId(paymentId, 'Local order ID') } : { orderId: positiveRecordId(paymentId, 'Local order ID') }) }])); }}>
      <button type="submit" disabled={!canEdit || request.busy}>Run batch recovery for this record</button>
    </form>
    <RequestStatus request={request} />
  </details>;
}

function Disputes({ cms, canEdit }) {
  const request = useRequest();
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(1);
  const [action, setAction] = useState('Contest');
  const [mode, setMode] = useState('All');
  const [disputeId, setDisputeId] = useState('');
  const [file, setFile] = useState(null);
  const [summary, setSummary] = useState('');
  const [evidenceType, setEvidenceType] = useState('');
  const [documentIds, setDocumentIds] = useState('');
  const [amount, setAmount] = useState('');
  const [acceptConfirmed, setAcceptConfirmed] = useState(false);
  const [submitted, setSubmitted] = useState(false);
  const submitLock = useRef(false);
  const submittedDisputes = useRef(new Set());
  const selectDispute = event => {
    const pending = submittedDisputes.current.has(event.target.value.trim());
    setDisputeId(event.target.value); setFile(null); setDocumentIds(''); setSummary(''); setEvidenceType(''); setAmount(''); setAcceptConfirmed(false); setSubmitted(pending); submitLock.current = pending;
  };
  return <details open><summary>Payment disputes and evidence</summary>
    <div className="payment-api-grid">
      <Field title="Dispute status (optional)"><input value={status} onChange={event => setStatus(event.target.value)} /></Field>
      {cms && <Mode all value={mode} onChange={event => setMode(event.target.value)} />}
    </div>
    <button type="button" disabled={request.busy} onClick={() => request.run(() => {
      const query = { ...(status.trim() ? { status: status.trim() } : {}), ...(cms ? { mode } : {}), page, pageSize: 25 };
      return cms ? api.fetchCmsDisputesPaged(query) : api.fetchHospitalDisputesPaged(query);
    })}>Load disputes</button>
    <div className="payment-api-actions"><button disabled={request.busy || page <= 1} onClick={() => { setPage(current => current - 1); request.run(() => (cms ? api.fetchCmsDisputesPaged : api.fetchHospitalDisputesPaged)({ ...(cms ? { mode } : {}), ...(status.trim() ? { status: status.trim() } : {}), page: page - 1, pageSize: 25 })); }}>Previous page</button><span>Page {page}</span><button disabled={request.busy} onClick={() => { setPage(current => current + 1); request.run(() => (cms ? api.fetchCmsDisputesPaged : api.fetchHospitalDisputesPaged)({ ...(cms ? { mode } : {}), ...(status.trim() ? { status: status.trim() } : {}), page: page + 1, pageSize: 25 })); }}>Next page</button>{cms && <button disabled={request.busy} onClick={() => request.run(() => api.fetchCmsDisputeInbox({ mode, page, pageSize: 25 }))}>Load webhook inbox</button>}</div>
    <div className="payment-api-grid"><RecordId title="Dispute ID" value={disputeId} onChange={selectDispute} required={false} disabled={request.busy} /></div>
    {cms && <section className="payment-workspace-card"><h3>Subscription dispute review</h3><p>Verify the original payment and compare the latest dispute evidence before reviewing eligibility.</p><div className="payment-api-actions"><button disabled={!canEdit || request.busy || !disputeId} onClick={() => request.run(() => api.verifyCmsDisputePayment(positiveRecordId(disputeId, 'Dispute ID')))}>Verify original payment</button><button disabled={!canEdit || request.busy || !disputeId} onClick={() => request.run(() => api.reconcileCmsDispute(positiveRecordId(disputeId, 'Dispute ID')))}>Refresh from Cashfree</button></div><Field title="Dispute action"><select value={action} onChange={event => setAction(event.target.value)}><option>Contest</option><option>Accept</option></select></Field><button disabled={!canEdit || request.busy || !disputeId} onClick={() => request.run(() => api.validateCmsDisputeAction(positiveRecordId(disputeId, 'Dispute ID'), action))}>Check action eligibility</button><p className="payment-api-muted">Evidence submission, contest and acceptance remain unavailable for CMS disputes.</p></section>}
    {!cms && <>
    <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      const id = positiveRecordId(disputeId, 'Dispute ID');
      const response = await (cms ? api.uploadCmsDisputeEvidence(id, file) : api.uploadHospitalDisputeEvidence(id, file, crypto.randomUUID()));
      const data = unwrapPaymentData(response);
      const documentId = data?.documentId ?? data?.gatewayDocumentId ?? data?.cashfreeDocumentId;
      if (documentId) setDocumentIds(current => [...new Set([...current.split(/[\s,]+/).filter(Boolean), String(documentId)])].join(', '));
      return response;
    }); }}><fieldset disabled={cms || !canEdit || request.busy || submitted}>
      <Field title="Evidence document (PDF, JPG or PNG)"><input key={disputeId} type="file" accept="application/pdf,image/jpeg,image/png" onChange={event => setFile(event.target.files?.[0] ?? null)} required /></Field>
      <button type="submit">Upload dispute evidence</button>
    </fieldset></form>
    <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      const id = positiveRecordId(disputeId, 'Dispute ID');
      if (submitLock.current) throw new Error('This dispute action was already submitted. Refresh disputes to check the result.');
      if (!summary.trim()) throw new Error('Enter an evidence summary before contesting the dispute.');
      const body = { summary: summary.trim(), evidenceType: evidenceType.trim() || null, documentIds: documentIds.split(/[\s,]+/).filter(Boolean), ...(amount ? { amount: paymentAmount(amount) } : {}) };
      submitLock.current = true; setSubmitted(true);
      submittedDisputes.current.add(id);
      return cms ? api.contestCmsDispute(id, body) : api.contestHospitalDispute(id, body, crypto.randomUUID());
    }); }}><fieldset disabled={cms || !canEdit || request.busy || submitted}>
      <div className="payment-api-grid">
        <Field title="Evidence summary"><textarea value={summary} onChange={event => setSummary(event.target.value)} required /></Field>
        <Field title="Evidence type (optional)"><input value={evidenceType} onChange={event => setEvidenceType(event.target.value)} /></Field>
        <Field title="Uploaded document IDs"><input value={documentIds} onChange={event => setDocumentIds(event.target.value)} placeholder="Separate document IDs with commas" /></Field>
        <Field title="Contested amount (₹, optional)"><input type="number" min="0.01" step="0.01" value={amount} onChange={event => setAmount(event.target.value)} /></Field>
      </div>
      <button type="submit">Contest dispute with evidence</button>
    </fieldset></form>
    <form onSubmit={event => { event.preventDefault(); request.run(async () => {
      if (!acceptConfirmed) throw new Error('Confirm acceptance of this dispute.');
      const id = positiveRecordId(disputeId, 'Dispute ID');
      if (submitLock.current) throw new Error('This dispute action was already submitted. Refresh disputes to check the result.');
      submitLock.current = true; setSubmitted(true);
      submittedDisputes.current.add(id);
      return cms ? api.acceptCmsDispute(id) : api.acceptHospitalDispute(id, crypto.randomUUID());
    }); }}><fieldset disabled={cms || !canEdit || request.busy || submitted}>
      <label className="payment-api-check"><input type="checkbox" checked={acceptConfirmed} onChange={event => setAcceptConfirmed(event.target.checked)} required />I accept dispute {disputeId || '—'} and understand this action cannot be undone</label>
      <button type="submit">Accept dispute</button>
    </fieldset></form>
    </>}
    {submitted && <p role="status">Dispute action submitted. Load disputes to check the saved result before any further action.</p>}
    <RequestStatus request={request} />
  </details>;
}

export default function PaymentAdministration({ scope = 'hospital', canEdit = false, initialSection, settingsOnly = false }) {
  const cms = scope === 'cms';
  const [section, setSection] = useState(['reports', 'collections', 'recovery', 'disputes', 'operations'].includes(initialSection) ? initialSection : 'merchant');
  const [settingsVersion, setSettingsVersion] = useState(0);
  const [activeSetupMode, setActiveSetupMode] = useState('Test');
  const notifySettingsChanged = () => setSettingsVersion(current => current + 1);
  return <section className="payment-api-panel" aria-label={cms ? 'CMS payment administration' : 'Hospital payment administration'}>
    {settingsOnly ? <><h2>Payment Settings</h2><MerchantSettings cms={cms} canEdit={canEdit} settingsVersion={settingsVersion} onModeChange={setActiveSetupMode} /></> : <>
    <h2>{cms ? 'CMS subscription payments' : 'Payment methods and merchant details'}</h2>
    <p>{cms ? 'Paste your Cashfree App ID and Secret Key in Cashfree merchant configuration below to collect subscription payments. Choose Test mode for sandbox credentials.' : 'Manage merchant payment settings here. Payment history is available on its own tab.'}</p>
    {!canEdit && <p>You have view-only access. Payment changes require the appropriate account permissions.</p>}
    <nav className="payment-workspace-tabs" aria-label="Payment sections">{[['merchant', 'Merchant settings'], ...(!cms ? [['collections', 'Collect payments']] : []), ['reports', 'Revenue & settlements'], ...(!cms ? [['recovery', 'Payment recovery']] : []), ['disputes', 'Disputes'], ['operations', 'More operations']].map(([key, title]) => <button type="button" key={key} aria-pressed={section === key} onClick={() => setSection(key)}>{title}</button>)}</nav>
    <div className="payment-workspace-content">
      <div hidden={section !== 'merchant'}><MerchantSettings cms={cms} canEdit={canEdit} settingsVersion={settingsVersion} onModeChange={setActiveSetupMode} /><Onboarding cms={cms} canEdit={canEdit} selectedMode={activeSetupMode} onUpdated={notifySettingsChanged} /></div>
      <div hidden={section !== 'reports'}><SettlementsAndReports cms={cms} canEdit={canEdit} initialOpen /></div>
      <div hidden={section !== 'disputes'}><Disputes cms={cms} canEdit={canEdit} /></div>
      {!cms && <><div hidden={section !== 'collections'}><HospitalPaymentTools canEdit={canEdit} /></div><div hidden={section !== 'recovery'}><HospitalReconciliation canEdit={canEdit} /><Refunds cms={cms} canEdit={canEdit} /></div></>}
      {cms && section === 'operations' && <Refunds cms={cms} canEdit={canEdit} />}
      <div hidden={section !== 'operations'}><PaymentOperations cms={cms} canEdit={canEdit} /></div>
    </div>
    </>}
  </section>;
}
