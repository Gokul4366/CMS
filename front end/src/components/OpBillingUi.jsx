import React, { useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import {
  QrCode, Landmark, CreditCard, RefreshCw,
  Calendar,
  CalendarDays,
  CheckCircle,
  Copy,
  ExternalLink,
  Eye,
  History,
  Link2,
  Printer,
  X,
} from "lucide-react";
import { PaidStamp, PaymentStatusBadge } from "./PaymentStatus";
import { formatIndianCurrency } from "../utils/format";
import "./OpBillingUi.css";
import {
  createHospitalPaymentOrder,
  fetchHospitalPaymentGatewayStatus,
  verifyHospitalPayment,
  fetchHospitalPaymentOrder,
  fetchHospitalBillingOrders,
  cancelHospitalPaymentOrder,
  createHospitalQr,
  reconcileHospitalQrOrder,
  createHospitalPaymentLink,
  reconcileHospitalPaymentLink,
  revokeHospitalPaymentLink,
  fetchInvoiceForCheckout,
  loadInvoicePaymentSettings,
  readInvoicePaymentTemplate,
} from '../utils/paymentApi';
import { unwrapPaymentData, paymentAmount, readHospitalRecoveryState } from '../utils/paymentApi';
import { runVerifiedCheckout, runVerifiedUpiQrElement } from '../utils/paymentApi';
import { assetUrl } from '../config/api';

const formatCurrency = (val) => formatIndianCurrency(val);

const formatDisplayDate = (value) => {
  const raw = String(value || "").slice(0, 10);
  const match = raw.match(/^(\d{4})-(\d{2})-(\d{2})$/);
  return match ? `${match[3]}-${match[2]}-${match[1]}` : raw;
};

const parseDisplayDate = (value) => {
  const raw = String(value || "").trim();
  const match = raw.match(/^(\d{2})-(\d{2})-(\d{4})$/);
  return match ? `${match[3]}-${match[2]}-${match[1]}` : raw;
};

const OpDatePickerField = ({ value, onChange }) => {
  const pickerRef = useRef(null);
  const openPicker = () => {
    const picker = pickerRef.current;
    if (!picker) return;
    if (typeof picker.showPicker === "function") {
      picker.showPicker();
    } else {
      picker.click();
    }
  };

  return (
    <span className="op-date-field">
      <input
        type="text"
        inputMode="numeric"
        placeholder="DD-MM-YYYY"
        value={formatDisplayDate(value)}
        onChange={(e) => onChange && onChange(parseDisplayDate(e.target.value))}
        className="op-form-input"
      />
      <button
        type="button"
        className="op-date-trigger"
        onClick={openPicker}
        title="Select date"
        aria-label="Select date"
      >
        <Calendar size={16} />
      </button>
      <input
        ref={pickerRef}
        className="op-native-date"
        type="date"
        value={value || ""}
        onChange={(e) => onChange && onChange(e.target.value)}
        tabIndex={-1}
        aria-hidden="true"
      />
    </span>
  );
};


export const OpBillingHeader = () => null;

export const PatientDoctorBanner = ({
  patientName = "Walk-in Patient",
  patientId = "OPD-00012345",
  doctorName = "Dr. Priya Sharma",
  doctorDepartment = "General Physician",
}) => {
  return (
    <div className="op-patient-doctor-banner">
      <div className="op-banner-patient">
        <strong>Patient: {patientName}</strong>
        <span>ID: {patientId}</span>
      </div>
      <div className="op-banner-doctor">
        <strong>Doctor: {doctorName}</strong>
        <span>{doctorDepartment}</span>
      </div>
    </div>
  );
};

export const BookedAppointmentField = ({
  appointments = [],
  selectedAppointmentId = "",
  onSelectAppointment,
  fieldError = "",
}) => {
  return (
    <div className="op-form-field">
      <label>Booked Appointment</label>
      <select
        value={selectedAppointmentId}
        onChange={(e) => onSelectAppointment && onSelectAppointment(e.target.value)}
        className={`op-form-select ${fieldError ? "is-invalid" : ""}`}
      >
        <option value="">Manual / walk-in billing (OP Consultation)</option>
        {appointments.map((a) => (
          <option value={a.id} key={a.id}>
            {a.patientName} - {a.date} - {a.time} ({a.doctorName})
          </option>
        ))}
      </select>
      {fieldError ? <small className="rc-field-error">{fieldError}</small> : null}
    </div>
  );
};

export const MiddleToolbarRow = ({
  appointmentListView = "today",
  onTabChange,
  todayCount = 0,
  pastCount = 0,
  appointmentDateFilter = "",
  onDateFilterChange,
  onClearDateFilter,
}) => {
  return (
    <div className="op-middle-toolbar">
      <div className="op-pill-tabs-container">
        <button
          type="button"
          className={`op-pill-tab ${appointmentListView === "today" ? "active" : "inactive"}`}
          onClick={() => onTabChange && onTabChange("today")}
        >
          <CalendarDays size={15} /> Today
          <span className="op-pill-tab-badge">{todayCount}</span>
        </button>
        <button
          type="button"
          className={`op-pill-tab ${appointmentListView === "past" ? "active" : "inactive"}`}
          onClick={() => onTabChange && onTabChange("past")}
        >
          <History size={15} /> Past
          <span className="op-pill-tab-badge">{pastCount}</span>
        </button>
      </div>

      <div className="op-date-clear-group">
        <div className="op-form-field">
          <label>Appointment Date</label>
          <OpDatePickerField
            value={appointmentDateFilter}
            onChange={onDateFilterChange}
          />
        </div>
        <button
          type="button"
          className="op-btn-clear-date"
          onClick={onClearDateFilter}
        >
          Clear Date
        </button>
      </div>
    </div>
  );
};

export const PaymentModeDiscountRow = ({
  paymentMode = "Cash",
  onPaymentModeChange,
  discount = "0",
  onDiscountChange,
  onDiscountBlur,
}) => {
  return (
    <div className="op-two-col-grid">
      <div className="op-form-field">
        <label>Payment Mode</label>
        <select
          value={paymentMode}
          onChange={(e) => onPaymentModeChange && onPaymentModeChange(e.target.value)}
          className="op-form-select"
        >
          <option value="Cashfree">Cashfree (UPI / Card / NetBanking)</option>
          <option value="UPI">UPI</option>
          <option value="Cash">Cash</option>
          <option value="Card">Card</option>
        </select>
      </div>

      <div className="op-form-field">
        <label>Discount (%)</label>
        <div className="op-discount-wrapper">
          <input
            type="number"
            min="0"
            max="100"
            step="0.01"
            value={discount}
            placeholder="0"
            onChange={(e) => onDiscountChange && onDiscountChange(e.target.value)}
            onBlur={onDiscountBlur}
            className="op-form-input"
          />
          <span className="op-discount-symbol">%</span>
        </div>
      </div>
    </div>
  );
};

export const ChargesBreakdownTable = ({
  consultationCharge = 0,
  serviceCharges = 0,
  discountAmount = 0,
  taxAmount = 0,
  totalAmount = 0,
}) => {
  return (
    <div className="op-breakdown-section">
      <strong className="op-breakdown-title">OP Billing Summary</strong>
      
      <div className="op-table-header-row">
        <span>DESCRIPTION</span>
        <span>AMOUNT</span>
        <span>DISCOUNT</span>
        <span>NET AMOUNT</span>
      </div>

      <div className="op-table-body-row">
        <span>OP Consultation Fee</span>
        <span>{formatCurrency(consultationCharge)}</span>
        <span>-{formatCurrency(discountAmount)}</span>
        <span>{formatCurrency(Math.max(0, consultationCharge - discountAmount))}</span>
      </div>

      {serviceCharges > 0 && (
        <div className="op-table-body-row">
          <span>Service / Procedure Charges</span>
          <span>{formatCurrency(serviceCharges)}</span>
          <span>₹0.00</span>
          <span>{formatCurrency(serviceCharges)}</span>
        </div>
      )}

      <div className="op-table-total-row">
        <span>Total</span>
        <span>{formatCurrency(consultationCharge + serviceCharges)}</span>
        <span>-{formatCurrency(discountAmount)}</span>
        <span>{formatCurrency(totalAmount)}</span>
      </div>
    </div>
  );
};

export const ThreeButtonActionBar = ({
  isPaid = false,
  onSubmit,
  onPreview,
  onPrint,
  disabled = false,
}) => {
  return (
    <div className="op-action-buttons-row">
      <button
        type="button"
        className="op-action-btn btn-preview"
        onClick={onPreview}
      >
        <Eye size={16} /> Preview
      </button>

      <button
        type="button"
        className="op-action-btn btn-print"
        onClick={onPrint}
      >
        <Printer size={16} /> Print
      </button>

      <button
        type="submit"
        onClick={onSubmit}
        className={`op-action-btn btn-submit ${isPaid ? "is-paid" : ""}`}
        disabled={disabled}
      >
        <CheckCircle size={16} /> {isPaid ? "✓ Paid" : "Submit"}
      </button>
    </div>
  );
};

/* Compatibility wrapper exports */
export const ChargeCardsGrid = (props) => null;
export const SummaryCardsRow = (props) => null;
export const TotalAmountCard = (props) => null;
export const PaymentActionButton = (props) => null;
export const BottomInfoCards = (props) => null;
export const VisitInfoRow = (props) => null;
export const PatientDoctorCard = (props) => null;


const checkoutInvoice = response => {
  const data = unwrapPaymentData(response);
  return data?.bill ?? data?.billing ?? data?.invoice ?? data ?? {};
};
const checkoutNumber = (source, names, fallback = 0) => {
  for (const name of names) if (source?.[name] != null && source[name] !== '' && Number.isFinite(Number(source[name]))) return Number(source[name]);
  return fallback;
};
const checkoutAmounts = bill => {
  const total = checkoutNumber(bill, ['totalAmount','TotalAmount','grandTotal','GrandTotal','netAmount','NetAmount','amount','Amount'], Number(bill?.totals?.total) || 0);
  const state = String(bill?.paymentStatus ?? bill?.PaymentStatus ?? bill?.status ?? '').toLowerCase();
  const paid = checkoutNumber(bill, ['paidAmount','PaidAmount','totalPaid','TotalPaid','amountPaid','AmountPaid'], state === 'paid' ? total : 0);
  const balance = Math.max(0, checkoutNumber(bill, ['balanceDue','BalanceDue','outstandingAmount','OutstandingAmount','balanceAmount','BalanceAmount','dueAmount','DueAmount','remainingAmount','balance'], total - paid));
  return { total, paid: Math.max(0, Math.round((total - balance) * 100) / 100), balance: Math.round(balance * 100) / 100 };
};
const readOrderResponse = value => {
  let result = value;
  for (let depth = 0; depth < 5; depth++) {
    if (!result || typeof result !== 'object') break;
    if (result.localOrderId || result.order?.localOrderId || result.checkout?.localOrderId || result.paymentSessionId) {
      return result;
    }
    const next = result.data ?? result.result;
    if (next == null || typeof next !== 'object') break;
    result = next;
  }
  return result;
};
const qrImageSource = response => {
  const value = readOrderResponse(response);
  const candidates = [value?.data?.payload, value?.payload, value?.data, value?.qr, value?.qrCode, value];
  let image = '';
  for (const source of candidates) {
    if (typeof source === 'string' && source) { image = source; break; }
    if (!source || typeof source !== 'object') continue;
    const found =
      source.qrcode ?? source.qrCode ?? source.qrImageUrl ?? source.qrCodeImageUrl ??
      source.qrCodeUrl ?? source.qrDataUrl ?? source.qrUrl ?? source.imageUrl ??
      source.qrImage ?? source.qrCodeImage ?? source.qrCodeBase64 ??
      source.qrImageBase64 ?? source.url;
    if (typeof found === 'string' && found) { image = found; break; }
  }
  if (typeof image !== 'string' || !image) return '';
  if (/^data:image\/(png|jpeg|webp);base64,/i.test(image)) return image;
  if (/^https?:\/\//i.test(image) || image.startsWith('/') || /^(uploads|images)\/[^:]+\.(png|jpe?g|webp)(\?.*)?$/i.test(image)) return assetUrl(image);
  const compact = image.replace(/\s+/g, '');
  if (/^[A-Za-z0-9+/=]+$/.test(compact) && (compact.startsWith('iVBOR') || compact.length > 100)) return 'data:image/png;base64,' + compact;
  return '';
};
const qrUpiPayloadUri = response => {
  const value = readOrderResponse(response);
  const candidate = value?.data?.payload ?? value?.payload;
  return typeof candidate === 'string' && /^upi:\/\//i.test(candidate.trim()) ? candidate.trim() : '';
};
const formatGatewayFailureMessage = failure => {
  const payload = failure?.payload;
  const base = failure?.message || 'Payment could not be completed.';
  if (!payload || typeof payload !== 'object') return base;
  const details = [];
  if (payload.localOrderId && !base.includes(String(payload.localOrderId))) {
    details.push(`Order Ref: ${payload.localOrderId}`);
  }
  if (payload.gatewayErrorCode && !base.includes(String(payload.gatewayErrorCode))) {
    details.push(`Gateway Code: ${payload.gatewayErrorCode}`);
  }
  if (payload.gatewayRequestId && !base.includes(String(payload.gatewayRequestId))) {
    details.push(`Request ID: ${payload.gatewayRequestId}`);
  }
  return details.length ? `${base} (${details.join(' · ')})` : base;
};

const normalizeCheckoutMethod = (value) => {
  const key = String(value || '').trim().toLowerCase();
  if (key.includes('card')) return 'card';
  if (key.includes('bank') || key.includes('netbanking')) return 'bank';
  if (key.includes('link')) return 'link';
  return 'upi';
};

const normalizeManualPaymentMethod = (value) => {
  const key = String(value || '').trim().toLowerCase();
  if (key === 'upi') return 'UPI';
  if (key === 'card') return 'Card';
  return 'Cash';
};

const trapDialogTabFocus = (event) => {
  if (event.key !== 'Tab') return;
  const items = [...event.currentTarget.querySelectorAll('button:not(:disabled), input:not(:disabled), select:not(:disabled), textarea:not(:disabled), summary, a[href]')];
  if (!items.length) return;
  const first = items[0], last = items[items.length - 1];
  if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last?.focus(); }
  else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first?.focus(); }
};

export function ManualPaymentModal({ invoice, onClose, onSubmit, canPay = true, initialMethod = 'Cash' }) {
  const id = invoice?.billingId ?? invoice?.BillingId ?? invoice?.billId ?? invoice?.BillId ?? invoice?.invoiceId ?? invoice?.id ?? invoice?.Id;
  const [bill, setBill] = useState(invoice || {});
  const [ready, setReady] = useState(false);
  const [paymentMethod, setPaymentMethod] = useState(() => normalizeManualPaymentMethod(initialMethod));
  const [amount, setAmount] = useState('');
  const [referenceNumber, setReferenceNumber] = useState('');
  const [billingOrders, setBillingOrders] = useState(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const lock = useRef(false);
  const previousFocus = useRef(typeof document !== 'undefined' ? document.activeElement : null);

  const { total, paid, balance } = checkoutAmounts(bill);
  const reservedAmount = Number(billingOrders?.reservedAmount ?? 0);
  const hasReservation = reservedAmount > 0 && billingOrders?.availableAmount != null;
  const availableAmount = hasReservation
    ? Math.max(0, Math.min(balance, Number(billingOrders.availableAmount)))
    : balance;

  useEffect(() => {
    let active = true;
    setReady(false);
    setError('');
    setBillingOrders(null);
    if (!id) {
      setError('Save this invoice before recording a manual payment.');
      return undefined;
    }

    Promise.allSettled([fetchInvoiceForCheckout(id), fetchHospitalBillingOrders(id)]).then(([billResult, ordersResult]) => {
      if (!active) return;
      if (billResult.status === 'rejected') {
        setError(billResult.reason?.message || 'Unable to load invoice.');
        return;
      }
      const fresh = { ...(invoice || {}), ...checkoutInvoice(billResult.value) };
      setBill(fresh);
      const figures = checkoutAmounts(fresh);
      const ordersData = ordersResult.status === 'fulfilled' ? unwrapPaymentData(ordersResult.value) : null;
      if (ordersData) {
        setBillingOrders(ordersData);
      } else if (ordersResult.status === 'rejected' && (ordersResult.reason?.status ?? 0) >= 500) {
        setError(ordersResult.reason?.message || 'Unable to check existing online payment requests. Verify invoice status before recording payment.');
      }
      const initialAmount = ordersData?.reservedAmount > 0 && ordersData?.availableAmount != null
        ? Math.max(0, Math.min(figures.balance, Number(ordersData.availableAmount)))
        : figures.balance;
      setAmount(initialAmount > 0 ? initialAmount.toFixed(2) : '0.00');
      setReady(true);
    });

    const original = previousFocus.current;
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    return () => {
      active = false;
      document.body.style.overflow = previousOverflow;
      original?.focus?.();
    };
  }, [id]);

  const handleSubmit = async (event) => {
    event.preventDefault();
    if (lock.current) return;
    setError('');

    if (!ready || !canPay) {
      setError('You cannot record a manual payment for this invoice.');
      return;
    }
    if (availableAmount <= 0) {
      setError(
        reservedAmount > 0
          ? 'The remaining balance is reserved by an active online payment request. Cancel it in Pay invoice first.'
          : 'This invoice has no remaining balance to collect.'
      );
      return;
    }

    let parsedAmount;
    try {
      parsedAmount = paymentAmount(amount);
    } catch (validationError) {
      setError(validationError.message);
      return;
    }

    if (parsedAmount > availableAmount) {
      setError(
        reservedAmount > 0
          ? `Amount exceeds the unreserved balance (${formatCurrency(availableAmount)}).`
          : `Amount exceeds the outstanding balance (${formatCurrency(availableAmount)}).`
      );
      return;
    }

    const trimmedReference = String(referenceNumber || '').trim();
    if (paymentMethod !== 'Cash' && !trimmedReference) {
      setError(`Transaction reference is required for ${paymentMethod} payments.`);
      return;
    }
    if (trimmedReference.length > 150) {
      setError('Payment notes or reference number must be 150 characters or fewer.');
      return;
    }

    lock.current = true;
    setBusy(true);
    try {
      await onSubmit?.({
        bill,
        paymentMode: paymentMethod,
        amount: parsedAmount,
        referenceNumber: trimmedReference,
      });
      onClose?.();
    } catch (failure) {
      setError(failure?.message || 'Unable to record manual payment.');
    } finally {
      lock.current = false;
      setBusy(false);
    }
  };

  const invoiceLabel = bill.invoiceNumber || bill.invoiceNo || bill.billNumber || invoice?.invoiceNo || invoice?.billNumber || `Invoice #${id}`;
  const patientLabel = bill.patientName || bill.customerName || invoice?.patientName || 'Patient';
  const statusLabel = balance === 0 && ready ? 'Paid' : paid > 0 ? 'Partially paid' : 'Pending';

  return createPortal(
    <div
      className="invoice-checkout-overlay"
      role="dialog"
      aria-modal="true"
      aria-label="Record manual payment"
      onKeyDown={(event) => {
        if (event.key === 'Escape' && !busy) onClose?.();
        trapDialogTabFocus(event);
      }}
    >
      <section className="manual-payment-card">
        <header className="manual-payment-header">
          <button
            type="button"
            className="manual-payment-close"
            aria-label="Close manual payment"
            autoFocus
            onClick={onClose}
            disabled={busy}
          >
            <X size={20} />
          </button>
          <div className="manual-payment-title-row">
            <div>
              <span className="manual-payment-eyebrow">MANUAL PAYMENT</span>
              <h2>Record payment</h2>
              <p className="manual-payment-subtitle">{invoiceLabel} — {patientLabel}</p>
            </div>
            <span className={`invoice-checkout-badge ${balance === 0 && ready ? 'is-paid' : ''}`}>
              {statusLabel}
            </span>
          </div>
          <div className="manual-payment-totals">
            <div>
              <span>Total</span>
              <strong>{formatCurrency(total)}</strong>
            </div>
            <div>
              <span>Paid</span>
              <strong className="manual-payment-paid">{formatCurrency(paid)}</strong>
            </div>
            <div>
              <span>Outstanding</span>
              <strong>{formatCurrency(balance)}</strong>
            </div>
          </div>
        </header>

        <form className="manual-payment-body" onSubmit={handleSubmit} noValidate>
          {!ready && !error ? <p className="manual-payment-status" role="status">Loading current invoice balance...</p> : null}

          {ready && balance > 0 && reservedAmount > 0 ? (
            <div className="invoice-checkout-pending" role="region" aria-label="Reserved online balance">
              <strong>{formatCurrency(reservedAmount)} reserved by active online payment</strong>
              <p>Available for manual collection: <strong>{formatCurrency(availableAmount)}</strong>. Cancel pending Cashfree requests in Pay invoice to collect the full balance manually.</p>
            </div>
          ) : null}

          <label className="manual-payment-field">
            <span>Payment method</span>
            <select
              aria-label="Payment method"
              value={paymentMethod}
              disabled={!ready || busy || availableAmount <= 0}
              onChange={(event) => {
                setPaymentMethod(event.target.value);
                setError('');
              }}
            >
              <option value="Cash">Cash</option>
              <option value="UPI">UPI</option>
              <option value="Card">Card</option>
            </select>
          </label>

          <label className="manual-payment-field">
            <span>Amount received (₹)</span>
            <input
              aria-label="Amount received"
              type="number"
              min="0.01"
              max={availableAmount > 0 ? availableAmount : undefined}
              step="0.01"
              value={amount}
              disabled={!ready || busy || availableAmount <= 0}
              onChange={(event) => {
                setAmount(event.target.value);
                setError('');
              }}
            />
            {ready && availableAmount > 0 ? (
              <small className="manual-payment-hint">
                Enter full or partial amount up to {formatCurrency(availableAmount)}.
              </small>
            ) : null}
          </label>

          <label className="manual-payment-field">
            <span>{paymentMethod === 'Cash' ? 'Payment notes (optional)' : 'Transaction reference'}</span>
            <input
              aria-label={paymentMethod === 'Cash' ? 'Payment notes (optional)' : 'Transaction reference'}
              type="text"
              maxLength={150}
              placeholder={
                paymentMethod === 'Cash'
                  ? 'Cash received at counter'
                  : paymentMethod === 'UPI'
                    ? 'Enter UPI transaction / UTR reference'
                    : 'Enter card approval / slip reference'
              }
              value={referenceNumber}
              disabled={!ready || busy || availableAmount <= 0}
              onChange={(event) => {
                setReferenceNumber(event.target.value);
                setError('');
              }}
            />
          </label>

          {error ? <p role="alert" className="invoice-checkout-error">{error}</p> : null}

          <div className="manual-payment-actions">
            <button type="button" className="manual-payment-cancel" onClick={onClose} disabled={busy}>
              Cancel
            </button>
            <button
              type="submit"
              className="manual-payment-submit"
              disabled={!canPay || !ready || busy || availableAmount <= 0}
            >
              {busy ? 'Recording...' : 'Record payment'}
            </button>
          </div>
        </form>
      </section>
    </div>,
    document.body
  );
}

export function InvoicePaymentCheckout({ invoice, onClose, onUpdated, canPay = true, initialMethod = 'upi' }) {
  const id = invoice?.billingId ?? invoice?.BillingId ?? invoice?.billId ?? invoice?.BillId ?? invoice?.invoiceId ?? invoice?.id ?? invoice?.Id;
  const [bill, setBill] = useState(invoice || {}), [ready, setReady] = useState(false);
  const [amount, setAmount] = useState(''), [method, setMethod] = useState(() => normalizeCheckoutMethod(initialMethod));
  const [instructions, setInstructions] = useState(null), [instructionError, setInstructionError] = useState('');
  const [gatewayStatus, setGatewayStatus] = useState(null);
  const [order, setOrder] = useState(null), [billingOrders, setBillingOrders] = useState(null);
  const [trackedQrOrderId, setTrackedQrOrderId] = useState(''), [qrBlocker, setQrBlocker] = useState(null);
  const [terminationPollingOrderId, setTerminationPollingOrderId] = useState('');
  const [recoveryOverrideByOrder, setRecoveryOverrideByOrder] = useState({});
  const [qrElementStatus, setQrElementStatus] = useState('idle');
  const [busy, setBusy] = useState(false), [error, setError] = useState(''), [notice, setNotice] = useState('');
  const lock = useRef(false), attempts = useRef({}), callback = useRef(onUpdated), closeCallback = useRef(onClose), lastPaid = useRef(0);
  const qrMountRef = useRef(null);
  const cancelPollTimer = useRef(null);
  const cancelPollToken = useRef(0);
  const mountedRef = useRef(true);
  const previousFocus = useRef(typeof document !== 'undefined' ? document.activeElement : null);
  callback.current = onUpdated;
  closeCallback.current = onClose;
  const { total, paid, balance } = checkoutAmounts(bill);
  const clearCancellationPolling = () => {
    cancelPollToken.current += 1;
    if (cancelPollTimer.current) {
      clearTimeout(cancelPollTimer.current);
      cancelPollTimer.current = null;
    }
    if (mountedRef.current) setTerminationPollingOrderId('');
  };
  const syncRecoveryWithOrders = (ordersData) => {
    const serverOrders = ordersData?.orders || [];
    const serverIds = new Set(serverOrders.map(item => item.localOrderId));
    setRecoveryOverrideByOrder(prev => {
      const next = {};
      for (const [key, val] of Object.entries(prev)) {
        if (serverIds.has(key)) next[key] = val;
      }
      return next;
    });
    if (trackedQrOrderId && !serverIds.has(trackedQrOrderId)) {
      setTrackedQrOrderId('');
    }
    if (qrBlocker?.localOrderId && !serverIds.has(qrBlocker.localOrderId) && !qrBlocker.requiresMerchantConfiguration) {
      setQrBlocker(null);
    }
  };
  const loadOrders = async () => {
    if (!id) return null;
    try {
      const data = unwrapPaymentData(await fetchHospitalBillingOrders(id));
      if (!mountedRef.current) return data;
      setBillingOrders(data);
      syncRecoveryWithOrders(data);
      return data;
    } catch {
      return null;
    }
  };
  useEffect(() => {
    mountedRef.current = true;
    let active = true; setReady(false); setError(''); setBillingOrders(null);
    setRecoveryOverrideByOrder({});
    setTrackedQrOrderId('');
    setQrBlocker(null);
    clearCancellationPolling();
    if (!id) { setError('Save this invoice before accepting payment.'); return () => { mountedRef.current = false; clearCancellationPolling(); }; }
    Promise.allSettled([fetchInvoiceForCheckout(id), fetchHospitalBillingOrders(id)]).then(([billResult, ordersResult]) => {
      if (!active) return;
      if (billResult.status === 'rejected') { setError(billResult.reason?.message || 'Unable to load invoice.'); return; }
      const fresh = checkoutInvoice(billResult.value);
      setBill(fresh);
      const fallbackInstructions = readInvoicePaymentTemplate(fresh?.clinic?.invoiceTemplate)?.paymentInstructions ?? null;
      setInstructions(current => current ?? fallbackInstructions);
      const figures = checkoutAmounts(fresh);
      const ordersData = ordersResult.status === 'fulfilled' ? unwrapPaymentData(ordersResult.value) : null;
      if (ordersData) {
        setBillingOrders(ordersData);
        syncRecoveryWithOrders(ordersData);
      } else if (ordersResult.status === 'rejected' && (ordersResult.reason?.status ?? 0) >= 500) {
        setError(ordersResult.reason?.message || 'Unable to load existing Cashfree payment requests. Refresh or check server logs before retrying.');
      }
      const initialAmount = ordersData?.availableAmount > 0 && ordersData.availableAmount < figures.balance
        ? Number(ordersData.availableAmount) : figures.balance;
      setAmount(initialAmount.toFixed(2));
      lastPaid.current = figures.paid;
      setReady(true);
    });
    if (typeof fetchHospitalPaymentGatewayStatus === 'function') {
      Promise.resolve(fetchHospitalPaymentGatewayStatus())
        .then(statusResponse => {
          if (!active || !statusResponse) return;
          const status = unwrapPaymentData(statusResponse);
          if (status && typeof status === 'object' && 'enabled' in status) setGatewayStatus(status);
        })
        .catch(() => {});
    }
    loadInvoicePaymentSettings({ activeOnly: true })
      .then(settings => { if (active && settings?.active) setInstructions(settings.active); })
      .catch(failure => {
        if (!active) return;
        if (failure?.status === 401 || failure?.status === 403 || failure?.status === 404) return;
        setInstructionError('Saved payment instructions could not be loaded. Gateway payments remain available.');
      });
    const original = previousFocus.current;
    const previousOverflow = document.body.style.overflow; document.body.style.overflow = 'hidden';
    return () => {
      active = false;
      mountedRef.current = false;
      clearCancellationPolling();
      document.body.style.overflow = previousOverflow;
      original?.focus?.();
    };
  }, [id]);
  const refreshInvoice = async () => {
    const [freshResponse, ordersData] = await Promise.all([fetchInvoiceForCheckout(id), loadOrders()]);
    const fresh = checkoutInvoice(freshResponse);
    const figures = checkoutAmounts(fresh); setBill(fresh); setReady(true);
    if (figures.paid > lastPaid.current || figures.balance === 0) {
      lastPaid.current = figures.paid;
      setOrder(null);
      attempts.current = {};
      setTrackedQrOrderId('');
      setQrBlocker(null);
      clearCancellationPolling();
      const nextAmount = ordersData?.availableAmount > 0 && ordersData.availableAmount < figures.balance
        ? Number(ordersData.availableAmount) : figures.balance;
      setAmount(nextAmount.toFixed(2));
      setNotice(figures.balance === 0 ? 'Payment Completed' : 'Partial payment verified. You can pay the remaining balance.');
      if (callback.current) await callback.current(fresh);
      if (figures.balance === 0) closeCallback.current?.();
    } else if (ordersData) {
      const nextAmount = ordersData.availableAmount > 0 && ordersData.availableAmount < figures.balance
        ? Number(ordersData.availableAmount)
        : figures.balance;
      setAmount(nextAmount.toFixed(2));
    }
    return { fresh, ordersData };
  };
  useEffect(() => {
    const activeTrackingId = order?.kind === 'link' ? order?.paymentLinkId : order?.localOrderId;
    if (!activeTrackingId || !ready) return undefined;
    let stopped = false, running = false, count = 0;
    const pollMs = order.kind === 'qr' ? 3000 : 5000;
    const maxPolls = order.kind === 'qr' ? 100 : 60;
    const checkStatus = async () => {
      if (running || stopped || lock.current || ++count > maxPolls) {
        if (count > maxPolls) clearInterval(timer);
        return;
      }
      running = true;
      try {
        const res = order.kind === 'qr'
          ? await reconcileHospitalQrOrder(order.localOrderId, { waitForPayment: true })
          : order.kind === 'link'
            ? await reconcileHospitalPaymentLink(order.paymentLinkId)
            : await fetchHospitalPaymentOrder(order.localOrderId);
        const state = unwrapPaymentData(res);
        const recovery = readHospitalRecoveryState(res);
        if (stopped || !mountedRef.current) return;
        const status = String(state?.paymentStatus ?? state?.status ?? state?.orderStatus ?? '').toLowerCase();
        if (recovery?.reservationReleased || status === 'cancelled' || status === 'canceled') {
          setOrder(null);
          attempts.current = {};
          setTrackedQrOrderId('');
          setQrBlocker(null);
          const { fresh, ordersData } = await refreshInvoice();
          if (callback.current && fresh) await callback.current(fresh);
          const hasRemainingAvailable = Number(ordersData?.availableAmount ?? 0) > 0 || recovery?.canRetryPayment;
          setNotice(
            hasRemainingAvailable
              ? (recovery?.message || 'Previous payment order was cancelled or expired and the balance has been released. Click Generate UPI QR to retry.')
              : 'Payment order was cancelled and its reservation released. Another active request still reserves the remaining invoice balance.'
          );
          clearInterval(timer);
          return;
        }
        if (recovery?.terminationRequested || status === 'terminationrequested') {
          setOrder(null);
          if (order.localOrderId) {
            setRecoveryOverrideByOrder(prev => ({ ...prev, [order.localOrderId]: recovery }));
          }
          await loadOrders();
          setNotice('Waiting for Cashfree cancellation confirmation');
          clearInterval(timer);
          return;
        }
        if (state?.qrAttemptExpired || ['expired', 'failed', 'user_dropped'].includes(status)) {
          setOrder(null);
          attempts.current = {};
          setTrackedQrOrderId('');
          await loadOrders();
          setNotice(
            order.kind === 'qr'
              ? recovery?.message || 'The previous UPI QR attempt did not complete. Resume or cancel the unpaid request before retrying.'
              : 'The payment request is ' + status + '. You can verify, resume, or cancel it after checking the invoice balance.'
          );
          clearInterval(timer);
          return;
        }
        if (state?.paymentConfirmed || ['paid', 'success', 'completed', 'partiallypaid', 'captured'].includes(status)) {
          clearInterval(timer);
          await refreshInvoice();
        }
      } catch { /* Keep manual reconciliation available when polling cannot reach the gateway. */ }
      finally { running = false; }
    };
    const timer = setInterval(checkStatus, pollMs);
    const onFocusOrVisible = () => {
      if (typeof document === 'undefined' || document.visibilityState === 'visible') {
        void checkStatus();
      }
    };
    if (typeof window !== 'undefined') window.addEventListener('focus', onFocusOrVisible);
    if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onFocusOrVisible);
    return () => {
      stopped = true;
      clearInterval(timer);
      if (typeof window !== 'undefined') window.removeEventListener('focus', onFocusOrVisible);
      if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', onFocusOrVisible);
    };
  }, [order?.localOrderId, order?.paymentLinkId, order?.kind, ready]);
  useEffect(() => {
    if (!ready || order?.kind !== 'qr' || method !== 'upi') {
      setQrElementStatus('idle');
      return undefined;
    }
    if (qrImageSource(order.response) || qrUpiPayloadUri(order.response)) {
      setQrElementStatus('displayed');
      return undefined;
    }
    const mountTarget = qrMountRef.current;
    if (!mountTarget) return undefined;

    let cancelled = false;
    let controller = null;
    setQrElementStatus('loading');

    void runVerifiedUpiQrElement({
      response: order.response,
      mountTarget,
      onController: (next) => {
        controller = next;
      },
      onQrDisplayed: () => {
        if (!cancelled) setQrElementStatus('displayed');
      },
      verify: () => verifyOrderAttempt(
        order.localOrderId,
        true,
        'Checkout updated. Checking verified Cashfree payment status.'
      ),
    }).catch((failure) => {
      if (cancelled || failure?.aborted) return;
      setQrElementStatus('error');
      setError(formatGatewayFailureMessage(failure));
      void loadOrders();
    });

    return () => {
      cancelled = true;
      controller?.destroy?.();
    };
  }, [order?.localOrderId, order?.kind, order?.response, method, ready]);
  const applyOrderRecoveryOutcome = async (localOrderId, recovery) => {
    if (!recovery || !mountedRef.current) return;
    if (recovery.paymentConfirmed) {
      attempts.current = {};
      setOrder(null);
      setTrackedQrOrderId('');
      setQrBlocker(null);
      clearCancellationPolling();
      setRecoveryOverrideByOrder({});
      const { fresh } = await refreshInvoice();
      if (checkoutAmounts(fresh).balance > 0) {
        setNotice(recovery.message || 'Partial payment verified and applied.');
      }
      return;
    }

    if (recovery.reservationReleased || recovery.canRetryPayment || recovery.status === 'Cancelled') {
      attempts.current = {};
      if (order?.localOrderId === localOrderId) setOrder(null);
      setTrackedQrOrderId('');
      setQrBlocker(null);
      clearCancellationPolling();
      setRecoveryOverrideByOrder(prev => {
        const next = { ...prev };
        delete next[localOrderId];
        return next;
      });
      const { fresh, ordersData } = await refreshInvoice();
      if (callback.current && fresh) await callback.current(fresh);
      setError('');
      const hasRemainingAvailable = Number(ordersData?.availableAmount ?? 0) > 0 || recovery.canRetryPayment;
      setNotice(
        hasRemainingAvailable
          ? (recovery.message || 'Unpaid payment request cancelled. You can now generate a UPI QR or choose another payment method.')
          : 'Payment order cancelled and its reservation released. Another active request still reserves the remaining invoice balance.'
      );
      return;
    }

    if (recovery.terminationRequested) {
      if (order?.localOrderId === localOrderId) setOrder(null);
      setTrackedQrOrderId('');
      setRecoveryOverrideByOrder(prev => ({
        ...prev,
        [localOrderId]: { ...recovery, canCancelOrder: false, canResumePayment: false, canVerify: true },
      }));
      await refreshInvoice();
      setError('');
      setNotice('Waiting for Cashfree cancellation confirmation');
      return;
    }

    if (recovery.canResumePayment) {
      setTrackedQrOrderId('');
      setQrBlocker(null);
    }

    setRecoveryOverrideByOrder(prev => ({
      ...prev,
      [localOrderId]: recovery,
    }));
    await refreshInvoice();
  };
  const startBoundedCancellationPolling = (localOrderId, isQrOrder = true) => {
    clearCancellationPolling();
    const token = cancelPollToken.current;
    setTerminationPollingOrderId(localOrderId);
    setError('');
    setNotice('Waiting for Cashfree cancellation confirmation');

    const backoffDelays = [1200, 2000, 3500, 5000];
    const scheduleNext = (attemptIndex) => {
      if (!mountedRef.current || cancelPollToken.current !== token || attemptIndex >= backoffDelays.length) {
        if (mountedRef.current && cancelPollToken.current === token) {
          setTerminationPollingOrderId('');
          setNotice('Waiting for Cashfree cancellation confirmation. Click Check Payment Status shortly to confirm release.');
        }
        return;
      }

      cancelPollTimer.current = setTimeout(async () => {
        if (!mountedRef.current || cancelPollToken.current !== token) return;
        try {
          const res = await (isQrOrder
            ? reconcileHospitalQrOrder(localOrderId, { waitForPayment: false })
            : verifyHospitalPayment({ localOrderId }));
          if (!mountedRef.current || cancelPollToken.current !== token) return;
          const recovery = readHospitalRecoveryState(res);
          if (recovery?.reservationReleased || recovery?.paymentConfirmed || recovery?.canRetryPayment || recovery?.status === 'Cancelled') {
            await applyOrderRecoveryOutcome(localOrderId, recovery);
            return;
          }
          if (recovery?.terminationRequested) {
            setRecoveryOverrideByOrder(prev => ({ ...prev, [localOrderId]: recovery }));
            scheduleNext(attemptIndex + 1);
            return;
          }
          await applyOrderRecoveryOutcome(localOrderId, recovery);
          setTerminationPollingOrderId('');
        } catch {
          if (!mountedRef.current || cancelPollToken.current !== token) return;
          scheduleNext(attemptIndex + 1);
        }
      }, backoffDelays[attemptIndex]);
    };

    scheduleNext(0);
  };
  const execute = async action => {
    if (lock.current) return; lock.current = true; setBusy(true); setError(''); setNotice('');
    try {
      await action();
    } catch (failure) {
      const recovery = readHospitalRecoveryState(failure?.payload);
      if (recovery?.localOrderId) {
        setRecoveryOverrideByOrder(prev => ({ ...prev, [recovery.localOrderId]: recovery }));
      }
      if (recovery?.terminationRequested && recovery.localOrderId) {
        await loadOrders();
        startBoundedCancellationPolling(recovery.localOrderId, true);
        return;
      }
      if (recovery?.reservationReleased && recovery.localOrderId) {
        await applyOrderRecoveryOutcome(recovery.localOrderId, recovery);
        return;
      }
      setError(formatGatewayFailureMessage(failure));
      if (failure?.status === 409 || failure?.status === 422 || failure?.status === 502) {
        await loadOrders();
      }
    }
    finally { lock.current = false; if (mountedRef.current) setBusy(false); }
  };
  const create = () => execute(async () => {
    if (!ready || !canPay) throw new Error('You cannot initiate payment for this invoice.');
    if (gatewayStatus?.enabled === false) throw new Error('Cashfree gateway is disabled or credentials are not verified for this hospital.');
    const selectedAmount = paymentAmount(amount);
    const { fresh } = await refreshInvoice(); const outstanding = checkoutAmounts(fresh).balance;
    if (outstanding === 0) return;
    if (selectedAmount > outstanding) throw new Error('The amount exceeds the current invoice balance.');
    const kind = method === 'upi' ? 'qr' : method === 'link' ? 'link' : 'checkout';
    if (kind === 'qr') {
      if (qrBlocker?.requiresMerchantConfiguration) {
        throw new Error(
          qrBlocker.message ||
            'Dynamic UPI QR cannot be loaded for this merchant configuration. Use Cashfree Checkout, Payment Link, or Manual Cash.'
        );
      }
      if (trackedQrOrderId) {
        throw new Error(
          `Previous UPI QR request (${trackedQrOrderId}) requires status verification or cancellation before retrying.`
        );
      }
    }
    const fingerprint = kind + ':' + selectedAmount;
    let attempt = attempts.current[fingerprint];
    if (!attempt) { attempt = { key: crypto.randomUUID() }; attempts.current[fingerprint] = attempt; }
    if (order?.kind === 'checkout' && order.response) attempt.response = order.response;
    if (!attempt.response) {
      try {
        if (kind === 'link') {
          const invoiceLabel = bill.invoiceNumber || bill.invoiceNo || bill.billNumber || `BILL-${id}`;
          attempt.response = await createHospitalPaymentLink({
            billingId: Number(id),
            amount: selectedAmount,
            idempotencyKey: attempt.key,
            expiryHours: 24,
            purpose: `${bill.billingType || 'Hospital'} invoice ${invoiceLabel}`.slice(0, 300),
          });
        } else {
          attempt.response = await (kind === 'qr' ? createHospitalQr : createHospitalPaymentOrder)({ billingId: Number(id), amount: selectedAmount, idempotencyKey: attempt.key });
        }
      } catch (failure) {
        if (kind === 'qr') {
          const failedLocalOrderId = String(failure?.payload?.localOrderId || '').trim();
          const recovery = readHospitalRecoveryState(failure?.payload);
          if (recovery?.reservationReleased || ['Cancelled', 'Expired', 'Failed'].includes(recovery?.status)) {
            delete attempts.current[fingerprint];
          }
          if (recovery?.terminationRequested && failedLocalOrderId) {
            delete attempts.current[fingerprint];
            await loadOrders();
            startBoundedCancellationPolling(failedLocalOrderId, true);
            return;
          }
          if (failure?.status === 422 && failure?.payload?.requiresMerchantConfiguration) {
            setQrBlocker({
              localOrderId: failedLocalOrderId,
              requiresMerchantConfiguration: true,
              message: formatGatewayFailureMessage(failure),
            });
            if (failedLocalOrderId) setTrackedQrOrderId(failedLocalOrderId);
          } else if (failure?.status === 400) {
            delete attempts.current[fingerprint];
          } else if (failedLocalOrderId && !recovery?.reservationReleased && !(failure?.status === 409 && recovery?.canResumePayment)) {
            setTrackedQrOrderId(failedLocalOrderId);
          }
          if (failure?.status === 409 && failedLocalOrderId && (failure?.payload?.gatewayOrderStatus === 'PAID' || recovery?.paymentConfirmed)) {
            await reconcileHospitalQrOrder(failedLocalOrderId, { waitForPayment: true });
            setTrackedQrOrderId('');
            setQrBlocker(null);
            await refreshInvoice();
            return;
          }
        }
        throw failure;
      }
    }
    const response = readOrderResponse(attempt.response);
    if (kind === 'link') {
      const paymentLinkId = response?.paymentLinkId ?? response?.id;
      const paymentLinkUrl = response?.paymentLinkUrl ?? response?.linkUrl ?? '';
      if (!paymentLinkId) throw new Error('The backend did not return a payment link ID. Check invoice status before trying again.');
      setOrder({ kind: 'link', paymentLinkId, linkUrl: paymentLinkUrl, response: attempt.response, amount: selectedAmount });
      await loadOrders();
      setNotice('Cashfree payment link created. Share it with the customer or verify after payment.');
      return;
    }
    const localOrderId = String(
      response?.localOrderId ??
      response?.LocalOrderId ??
      response?.order?.localOrderId ??
      response?.order?.LocalOrderId ??
      response?.checkout?.localOrderId ??
      response?.checkout?.LocalOrderId ??
      ''
    ).trim();
    if (!localOrderId) throw new Error('The backend did not return a local order ID. Check invoice status before trying again.');
    if (kind === 'qr') {
      setTrackedQrOrderId('');
      setQrBlocker(null);
      if (!qrImageSource(attempt.response) && !qrUpiPayloadUri(attempt.response)) {
        const paymentSessionId = response?.paymentSessionId ?? response?.payment_session_id;
        if (!paymentSessionId) {
          throw new Error('The backend did not return a Cashfree payment session ID for the UPI QR element. Refresh payment status before retrying.');
        }
      }
    }
    setOrder({ kind, localOrderId, response: attempt.response, amount: selectedAmount });
    await loadOrders();
    if (kind === 'checkout') {
      await runVerifiedCheckout({ response: attempt.response, verify: () => verifyHospitalPayment({ localOrderId }) });
      const { fresh: verifiedFresh } = await refreshInvoice();
      const verified = checkoutAmounts(verifiedFresh);
      if (verified.paid <= lastPaid.current && verified.balance > 0) setNotice('Checkout returned. Refresh status if payment allocation is still pending.');
    }
  });
  const verifyOrderAttempt = async (localOrderId, isQrOrder, pendingMessage) => {
    try {
      const res = await (isQrOrder
        ? reconcileHospitalQrOrder(localOrderId, { waitForPayment: true })
        : verifyHospitalPayment({ localOrderId }));
      const state = unwrapPaymentData(res);
      const recovery = readHospitalRecoveryState(res);

      if (recovery?.paymentConfirmed) {
        await applyOrderRecoveryOutcome(localOrderId, recovery);
        return true;
      }

      if (recovery && !recovery.paymentConfirmed) {
        if (recovery.reservationReleased || recovery.canRetryPayment || recovery.status === 'Cancelled') {
          await applyOrderRecoveryOutcome(localOrderId, recovery);
          return false;
        }
        if (recovery.terminationRequested) {
          await applyOrderRecoveryOutcome(localOrderId, recovery);
          return false;
        }
        if (state?.qrAttemptExpired || ['failed', 'expired'].includes(String(state?.status || '').toLowerCase())) {
          attempts.current = {};
          setTrackedQrOrderId('');
          if (order?.localOrderId === localOrderId) setOrder(null);
        } else if (recovery.canResumePayment) {
          setTrackedQrOrderId('');
          setQrBlocker(null);
        }
        setRecoveryOverrideByOrder(prev => ({ ...prev, [localOrderId]: recovery }));
        await refreshInvoice();
        setNotice(recovery.message || pendingMessage);
        return false;
      }
    } catch (failure) {
      const recovery = readHospitalRecoveryState(failure?.payload);
      if (failure?.status === 409 && (failure?.payload?.status === 'AwaitingPayment' || recovery)) {
        if (recovery?.localOrderId) {
          setRecoveryOverrideByOrder(prev => ({ ...prev, [recovery.localOrderId]: recovery }));
        }
        await refreshInvoice();
        setNotice(recovery?.message || pendingMessage);
        return false;
      }
      throw failure;
    }
    attempts.current = {};
    setTrackedQrOrderId('');
    setQrBlocker(null);
    const { fresh } = await refreshInvoice();
    if (checkoutAmounts(fresh).balance > 0) setNotice('Latest invoice status loaded. Only verified payments are included.');
    return true;
  };
  const verifyLinkAttempt = async (paymentLinkId) => {
    const state = unwrapPaymentData(await reconcileHospitalPaymentLink(paymentLinkId));
    const { fresh } = await refreshInvoice();
    if (checkoutAmounts(fresh).balance > 0 && !state?.paymentConfirmed) {
      setNotice('No completed payment found for this Cashfree payment link yet. Share the link or cancel it to release the reserved balance.');
    }
  };
  const check = () => execute(async () => {
    if (order?.kind === 'link' && order?.paymentLinkId) {
      await verifyLinkAttempt(order.paymentLinkId);
      return;
    }
    const { fresh, ordersData } = await refreshInvoice();
    const figures = checkoutAmounts(fresh);
    if (figures.balance === 0) return;

    const serverOrders = ordersData?.orders || [];
    const serverLinks = ordersData?.paymentLinks || [];
    const trackedOrder = trackedQrOrderId
      ? serverOrders.find(item => item.localOrderId === trackedQrOrderId)
      : null;
    const priorityOrder =
      (order?.localOrderId ? { localOrderId: order.localOrderId, isQrOrder: order.kind === 'qr' } : null) ||
      trackedOrder ||
      (trackedQrOrderId && Number(ordersData?.availableAmount ?? 0) < figures.balance
        ? { localOrderId: trackedQrOrderId, isQrOrder: true }
        : null) ||
      serverOrders.find(item => item.status === 'TerminationRequested' && item.canVerify) ||
      serverOrders.find(item => item.canVerify) ||
      null;

    if (priorityOrder) {
      await verifyOrderAttempt(
        priorityOrder.localOrderId,
        priorityOrder.isQrOrder ?? true,
        'No completed payment found at Cashfree yet. Only verified payments are included.'
      );
      return;
    }
    if (serverLinks.length === 1 && serverLinks[0].canReconcile) {
      await verifyLinkAttempt(serverLinks[0].paymentLinkId);
      return;
    }
    setTrackedQrOrderId('');
    setQrBlocker(null);
    if (figures.balance > 0) setNotice('Latest invoice status loaded. Only verified payments are included.');
  });
  const verifyExistingOrder = item => execute(() => verifyOrderAttempt(
    item.localOrderId,
    item.isQrOrder ?? true,
    'No completed payment found at Cashfree yet. You can resume payment or cancel the unpaid request.'
  ));
  const resumePendingQrOrder = item => execute(async () => {
    const merged = { ...item, ...(recoveryOverrideByOrder[item.localOrderId] || {}) };
    const sessionId = merged.paymentSessionId || item.paymentSessionId;
    if (!canPay || !sessionId || merged.terminationRequested) {
      throw new Error('This UPI QR payment session cannot be resumed.');
    }
    setError('');
    setTrackedQrOrderId('');
    setQrBlocker(null);
    setMethod('upi');
    setOrder({
      kind: 'qr',
      localOrderId: item.localOrderId,
      response: { ...item, paymentSessionId: sessionId },
      amount: item.amount,
    });
  });
  const resumeExistingOrder = item => execute(async () => {
    const merged = { ...item, ...(recoveryOverrideByOrder[item.localOrderId] || {}) };
    const sessionId = merged.paymentSessionId || item.paymentSessionId;
    if (!canPay || !sessionId || merged.terminationRequested) {
      throw new Error('This payment request cannot be resumed.');
    }
    setMethod(current => ['upi', 'link'].includes(current) ? 'card' : current);
    setOrder({
      kind: 'checkout',
      localOrderId: item.localOrderId,
      response: { ...item, paymentSessionId: sessionId },
      amount: item.amount,
    });
    await runVerifiedCheckout({
      response: { ...item, paymentSessionId: sessionId },
      verify: () => verifyHospitalPayment({ localOrderId: item.localOrderId }),
    });
    const { fresh } = await refreshInvoice();
    const verified = checkoutAmounts(fresh);
    if (verified.paid <= lastPaid.current && verified.balance > 0) {
      setNotice('Checkout returned. Refresh status or cancel the unpaid request to switch payment methods.');
    }
  });
  const cancelExistingOrder = item => execute(async () => {
    if (!canPay) throw new Error('You cannot cancel payment requests for this invoice.');
    const res = await cancelHospitalPaymentOrder(item.localOrderId);
    const recovery = readHospitalRecoveryState(res) || { localOrderId: item.localOrderId };
    if (recovery.terminationRequested) {
      await loadOrders();
      startBoundedCancellationPolling(item.localOrderId, item.isQrOrder ?? order?.kind === 'qr');
      return;
    }
    if (recovery.paymentConfirmed) {
      await applyOrderRecoveryOutcome(item.localOrderId, recovery);
      return;
    }
    await applyOrderRecoveryOutcome(item.localOrderId, {
      ...recovery,
      reservationReleased: recovery.reservationReleased ?? true,
    });
  });
  const cancelExistingLink = item => execute(async () => {
    if (!canPay) throw new Error('You cannot cancel payment links for this invoice.');
    await revokeHospitalPaymentLink(item.paymentLinkId);
    attempts.current = {};
    if (String(order?.paymentLinkId) === String(item.paymentLinkId)) setOrder(null);
    await refreshInvoice();
    setNotice('Payment link revoked. You can now choose another Cashfree payment method.');
  });
  const copyLinkUrl = async (url) => {
    if (!url) return;
    try {
      if (navigator?.clipboard?.writeText) await navigator.clipboard.writeText(url);
      setNotice('Payment link copied.');
    } catch {
      setNotice('Copy the link manually: ' + url);
    }
  };
  const activePendingOrders = (billingOrders?.orders || []).filter(item => item.localOrderId !== order?.localOrderId);
  const activePendingLinks = (billingOrders?.paymentLinks || []).filter(item => String(item.paymentLinkId) !== String(order?.paymentLinkId));
  const reservedAmount = Number(billingOrders?.reservedAmount ?? 0);
  const reservedPaymentLinkAmount = Number(billingOrders?.reservedPaymentLinkAmount ?? 0);
  const availableUnreservedBalance = billingOrders?.availableAmount != null ? Number(billingOrders.availableAmount) : balance;
  const hasAnyTerminationPending = Boolean(
    terminationPollingOrderId ||
    (billingOrders?.orders || []).some(item => {
      const merged = { ...item, ...(recoveryOverrideByOrder[item.localOrderId] || {}) };
      return merged.terminationRequested || item.status === 'TerminationRequested';
    })
  );
  const image = order?.kind === 'qr' ? qrImageSource(order.response) : '';
  const upiUri = order?.kind === 'qr' ? qrUpiPayloadUri(order.response) : '';
  const hasBlockingTrackedQr = Boolean(
    trackedQrOrderId && !activePendingOrders.some(item => item.localOrderId === trackedQrOrderId)
  );
  const insufficientUnreservedForUpi = Boolean(
    billingOrders && availableUnreservedBalance <= 0 && activePendingOrders.length > 0
  );
  const qrBlockedByRecovery = Boolean(hasBlockingTrackedQr || qrBlocker?.requiresMerchantConfiguration);
  const tabs = [
    ['upi', QrCode, 'Scan UPI QR'],
    ['card', CreditCard, 'Credit / Debit Card'],
    ['bank', Landmark, 'Internet Banking'],
    ['link', Link2, 'Payment Link'],
  ];
  return createPortal(<div className="invoice-checkout-overlay" role="dialog" aria-modal="true" aria-label="Invoice payment" onKeyDown={event => {
    if (event.key === 'Escape' && !busy) onClose?.();
    if (event.key === 'Tab') {
      const items = [...event.currentTarget.querySelectorAll('button:not(:disabled), input:not(:disabled), summary, a[href]')];
      const first = items[0], last = items[items.length - 1];
      if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last?.focus(); }
      else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first?.focus(); }
    }
  }}>
    <section className="invoice-checkout-card">
      <header className="invoice-checkout-header"><button type="button" className="invoice-checkout-close" aria-label="Close invoice payment" autoFocus onClick={onClose} disabled={busy}><X size={22} /></button><span className="invoice-checkout-eyebrow">INVOICE OUTSTANDING{gatewayStatus?.enabled ? ` · CASHFREE ${String(gatewayStatus.mode || 'TEST').toUpperCase()}` : ''}</span><span className={'invoice-checkout-badge ' + (balance === 0 && ready ? 'is-paid' : '')}>{balance === 0 && ready ? 'Payment Completed' : paid > 0 ? 'Partially paid' : 'Sent'}</span><h2>{bill.invoiceNumber || bill.invoiceNo || bill.billNumber || invoice?.invoiceNo || invoice?.billNumber || 'Invoice #' + id}</h2><p>Customer: <strong>{bill.patientName || bill.customerName || invoice?.patientName || 'Patient'}</strong></p><div className="invoice-checkout-totals"><div><span>Total Amount</span><strong>{formatCurrency(total)}</strong></div><div><span>Total Paid</span><strong className="invoice-checkout-paid">{formatCurrency(paid)}</strong></div><div><span>Balance Due</span><strong>{formatCurrency(balance)}</strong></div></div></header>
      <div className="invoice-checkout-body">
        {!ready && !error && <p role="status">Loading current invoice balance...</p>}
        {gatewayStatus?.enabled === false && <p role="alert" className="invoice-checkout-error">Cashfree gateway is currently disabled or unverified for this hospital. Ask an Admin to enable Cashfree settings.</p>}
        {balance > 0 && reservedPaymentLinkAmount > 0 && activePendingOrders.length === 0 && <div className="invoice-checkout-pending" role="region" aria-label="Pending payment links">
          <strong>Existing payment link reserving {formatCurrency(reservedPaymentLinkAmount)}</strong>
          <p>An active hosted Cashfree payment link is holding {formatCurrency(reservedPaymentLinkAmount)} on this invoice. Available unreserved balance: {formatCurrency(availableUnreservedBalance)}.</p>
          {activePendingLinks.map(item => <div key={item.paymentLinkId} className="invoice-checkout-pending-item">
            <div>
              <strong>Payment Link #{item.paymentLinkId} · {formatCurrency(item.amount)}</strong>
              <span>Status: {item.status}{item.isExpired ? ' (Expired)' : ''}</span>
            </div>
            <div className="invoice-checkout-pending-actions">
              {item.paymentLinkUrl && <a className="invoice-checkout-link-anchor" href={item.paymentLinkUrl} target="_blank" rel="noopener noreferrer"><ExternalLink size={14} /> Open link</a>}
              {item.paymentLinkUrl && <button type="button" disabled={busy} onClick={() => copyLinkUrl(item.paymentLinkUrl)}><Copy size={14} /> Copy link</button>}
              {item.canReconcile && <button type="button" disabled={busy} onClick={() => execute(() => verifyLinkAttempt(item.paymentLinkId))}>Check link status</button>}
              {item.canRevoke && <button type="button" className="is-danger" disabled={busy || !canPay} onClick={() => cancelExistingLink(item)}>Revoke payment link</button>}
            </div>
          </div>)}
        </div>}
        {balance > 0 && activePendingOrders.length > 0 && <div className="invoice-checkout-pending" role="region" aria-label="Pending payment requests">
          <strong>Existing payment request reserving {formatCurrency(reservedAmount)}</strong>
          <p>{hasAnyTerminationPending
            ? 'Cancellation was submitted to Cashfree for an existing order. Wait for confirmation before starting a new payment.'
            : 'An unpaid Cashfree request is holding part or all of this invoice balance. Verify its status, resume payment, or cancel it to release the balance.'}</p>
          {activePendingOrders.map(item => {
            const merged = { ...item, ...(recoveryOverrideByOrder[item.localOrderId] || {}) };
            const isTermPending = Boolean(
              merged.terminationRequested ||
              merged.status === 'TerminationRequested' ||
              terminationPollingOrderId === item.localOrderId
            );
            const canVerifyItem = Boolean(merged.canVerify ?? item.canVerify ?? merged.requiresReconciliation);
            const canResumeItem = !isTermPending && Boolean(
              (merged.canResumePayment ?? (item.canResumeQr || item.canResumeCheckout)) &&
              (merged.paymentSessionId || item.paymentSessionId) &&
              !order
            );
            const canCancelItem = !isTermPending && Boolean(merged.canCancelOrder ?? item.canCancel);
            return <div key={item.localOrderId} className="invoice-checkout-pending-item">
              <div>
                <strong>{item.isQrOrder ? 'UPI QR Request' : 'Cashfree Checkout'} · {formatCurrency(item.amount)}</strong>
                <span>Status: {isTermPending ? 'Waiting for Cashfree cancellation confirmation' : merged.status || item.status}{item.isExpired ? ' (Expired locally)' : ''} · Order {item.gatewayOrderId || item.localOrderId}</span>
              </div>
              <div className="invoice-checkout-pending-actions">
                {canVerifyItem && <button type="button" disabled={busy} onClick={() => verifyExistingOrder(item)}>Check Payment Status</button>}
                {canResumeItem && (
                  <button
                    type="button"
                    disabled={busy || !canPay}
                    onClick={() => (item.isQrOrder || item.canResumeQr) ? resumePendingQrOrder(item) : resumeExistingOrder(item)}
                  >
                    Resume Payment
                  </button>
                )}
                {canCancelItem && <button type="button" className="is-danger" disabled={busy || !canPay} onClick={() => cancelExistingOrder(item)}>Cancel Existing Payment</button>}
              </div>
            </div>;
          })}
        </div>}
        {balance > 0 && hasBlockingTrackedQr && <div className="invoice-checkout-pending" role="region" aria-label="Unverified UPI QR order">
          <strong>Previous UPI QR request ({trackedQrOrderId}) requires status check</strong>
          <p>Check whether Cashfree completed or rejected this attempt before retrying or cancelling it.</p>
          <div className="invoice-checkout-pending-actions">
            <button type="button" disabled={busy} onClick={() => verifyOrderAttempt(trackedQrOrderId, true, 'No completed payment found at Cashfree yet.')}>Check Payment Status</button>
            {canPay && <button type="button" className="is-danger" disabled={busy} onClick={() => cancelExistingOrder({ localOrderId: trackedQrOrderId, isQrOrder: true })}>Cancel Existing Payment</button>}
          </div>
        </div>}
        <label className="invoice-checkout-amount"><strong>Enter Amount to Pay (INR)</strong><span>You can pay the full amount or any partial amount up to {formatCurrency(availableUnreservedBalance > 0 ? availableUnreservedBalance : balance)}.</span><input aria-label="Amount to pay" type="number" min="0.01" max={balance} step="0.01" value={amount} disabled={!ready || busy || !!order || balance === 0} onChange={event => setAmount(event.target.value)} /></label>
        <div className="invoice-checkout-presets"><button type="button" disabled={busy || !!order || !balance} onClick={() => setAmount(balance.toFixed(2))}>Pay Full ({formatCurrency(balance)})</button><button type="button" disabled={busy || !!order || !balance} onClick={() => setAmount((Math.round(balance * 50) / 100).toFixed(2))}>Pay 50% ({formatCurrency(Math.round(balance * 50) / 100)})</button></div>
        <div className="invoice-checkout-methods" role="tablist" aria-label="Invoice payment method">{tabs.map(([key, Icon, title]) => <button type="button" role="tab" key={key} aria-selected={method === key} disabled={busy || gatewayStatus?.enabled === false || (!!order && order.kind !== (key === 'upi' ? 'qr' : key === 'link' ? 'link' : 'checkout')) || (key === 'bank' && instructions?.netBankingEnabled === false) || (key === 'link' && gatewayStatus?.paymentLinksEnabled === false)} onClick={() => setMethod(key)}><Icon size={28} /><span>{title}</span></button>)}</div>
        <section className="invoice-checkout-method-panel" role="tabpanel">
          {order && readOrderResponse(order.response)?.mode && <p className="invoice-checkout-note">Payment environment: {readOrderResponse(order.response).mode}</p>}
          {method === 'upi' ? <><h3>Scan QR Code with any UPI App</h3><p>Open Google Pay, PhonePe, Paytm, or CRED on your phone and scan the QR below to pay <strong>{formatCurrency(Number(amount) || 0)}</strong>.</p><div className="invoice-checkout-qr">{image ? <img src={image} alt={'Cashfree UPI QR for ' + formatCurrency(order.amount)} /> : upiUri ? <div><QrCode size={48} /><p>Scan or open the Cashfree UPI payment URI below:</p><a className="invoice-checkout-link-anchor" href={upiUri} rel="noopener noreferrer">{upiUri}</a></div> : order?.kind === 'qr' ? <div className="invoice-checkout-cf-qr-wrap"><div ref={qrMountRef} className="invoice-checkout-cf-qr-mount" data-testid="cashfree-upi-qr-mount" />{qrElementStatus === 'loading' && <p className="invoice-checkout-note" role="status">Loading Cashfree UPI QR element...</p>}{qrElementStatus === 'displayed' && <p className="invoice-checkout-note" role="status">Cashfree UPI QR ready — scan to pay {formatCurrency(order.amount)}.</p>}</div> : <div><QrCode size={64} /><p>Generate a secure QR for this invoice amount.</p></div>}</div><h4>Scan with Google Pay, PhonePe, Paytm, or BHIM</h4>{instructions?.upiId && <p className="invoice-checkout-note">Merchant UPI reference: {instructions.upiId}</p>}</>
            : method === 'link' ? <><h3>Hosted Cashfree Payment Link</h3><p>Generate a shareable payment link for <strong>{formatCurrency(Number(amount) || 0)}</strong> so the customer can pay via UPI, card, or net banking from their own device.</p>{order?.kind === 'link' && order.linkUrl ? <div className="invoice-checkout-gateway"><Link2 size={32} /><strong>Payment link ready (#{order.paymentLinkId})</strong><span style={{ wordBreak: 'break-all' }}>{order.linkUrl}</span><div className="invoice-checkout-pending-actions"><button type="button" disabled={busy} onClick={() => copyLinkUrl(order.linkUrl)}><Copy size={14} /> Copy link</button><a className="invoice-checkout-link-anchor" href={order.linkUrl} target="_blank" rel="noopener noreferrer"><ExternalLink size={14} /> Open checkout link</a></div></div> : <div className="invoice-checkout-gateway"><Link2 size={40} /><strong>Cashfree hosted link</strong><span>Available balance is reserved while the link remains active.</span></div>}</>
            : <><h3>{method === 'card' ? 'Pay securely by card' : 'Pay using internet banking'}</h3><p>{method === 'card' ? instructions?.cardInstructions || 'Continue to Cashfree and select Credit / Debit Card to complete payment.' : instructions?.netBankingInstructions || 'Continue to Cashfree, select your bank and authorise the payment.'}</p>{method === 'bank' && instructions?.netBankingBanks && <p>Bank information: {instructions.netBankingBanks}</p>}{method === 'bank' && instructions?.bankName && <div className="invoice-checkout-bank"><strong>Receiving account reference</strong><dl><dt>Account holder</dt><dd>{instructions.accountHolderName}</dd><dt>Bank</dt><dd>{instructions.bankName}</dd><dt>Account number</dt><dd>{instructions.accountNumber}</dd><dt>IFSC</dt><dd>{instructions.ifscCode}</dd>{instructions.branch && <><dt>Branch</dt><dd>{instructions.branch}</dd></>}</dl><p>Cashfree payments are verified automatically. A separate bank transfer requires billing staff to confirm receipt.</p></div>}<div className="invoice-checkout-gateway"><CreditCard size={40} /><strong>Secure checkout by Cashfree</strong><span>Your payment environment is selected by the hospital merchant configuration.</span></div></>}
          {balance > 0 && <button className="invoice-checkout-pay" type="button" disabled={!canPay || !ready || busy || gatewayStatus?.enabled === false || ((method === 'upi' || method === 'link') && !!order) || (method === 'upi' && (qrBlockedByRecovery || insufficientUnreservedForUpi || hasAnyTerminationPending))} onClick={create}>{busy ? 'Processing...' : method === 'upi' ? order ? 'QR ready - awaiting payment' : hasAnyTerminationPending ? 'Waiting for Cashfree cancellation confirmation' : qrBlockedByRecovery ? 'Check status or cancel existing request first' : insufficientUnreservedForUpi ? 'Resume or cancel existing request above' : 'Generate UPI QR' : method === 'link' ? order ? 'Payment link active - awaiting payment' : 'Generate Payment Link' : 'Continue to Cashfree'}</button>}
        </section>
        <div className="invoice-checkout-status-actions"><button type="button" onClick={check} disabled={busy || !id}><RefreshCw size={16} />Refresh payment status</button>{order?.localOrderId && !(recoveryOverrideByOrder[order.localOrderId]?.terminationRequested) && <button type="button" onClick={() => cancelExistingOrder({ localOrderId: order.localOrderId, isQrOrder: order.kind === 'qr' })} disabled={busy || !canPay}>Cancel Existing Payment</button>}{order?.paymentLinkId && <button type="button" onClick={() => cancelExistingLink({ paymentLinkId: order.paymentLinkId })} disabled={busy || !canPay}>Revoke payment link</button>}{order && <span>Amount locked to this payment request until allocation is confirmed.</span>}</div>
        {instructionError && <p className="invoice-checkout-note">{instructionError}</p>}{error && <p role="alert" className="invoice-checkout-error">{error}</p>}{notice && <p role="status" className="invoice-checkout-notice">{notice}</p>}
        {instructions?.terms && <details className="invoice-checkout-terms"><summary>Payment terms</summary><p>{instructions.terms}</p></details>}{instructions?.footerText && <footer className="invoice-checkout-footer">{instructions.footerText}</footer>}
      </div>
    </section>
  </div>, document.body);
}
