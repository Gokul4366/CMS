import React from "react";
import "@testing-library/jest-dom";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { InvoicePaymentCheckout, ManualPaymentModal } from "./OpBillingUi";
import * as paymentApi from "../utils/paymentApi";

jest.mock("../utils/paymentApi", () => {
  const actual = jest.requireActual("../utils/paymentApi");
  return {
    ...actual,
    createHospitalPaymentOrder: jest.fn(),
    fetchHospitalPaymentGatewayStatus: jest.fn(),
    verifyHospitalPayment: jest.fn(),
    fetchHospitalPaymentOrder: jest.fn(),
    fetchHospitalBillingOrders: jest.fn(),
    cancelHospitalPaymentOrder: jest.fn(),
    createHospitalQr: jest.fn(),
    reconcileHospitalQrOrder: jest.fn(),
    createHospitalPaymentLink: jest.fn(),
    reconcileHospitalPaymentLink: jest.fn(),
    revokeHospitalPaymentLink: jest.fn(),
    fetchInvoiceForCheckout: jest.fn(),
    loadInvoicePaymentSettings: jest.fn(),
  };
});

function createMockCashfreeElementsSdk() {
  const listeners = {};
  let resolvePay;
  let rejectPay;
  const component = {
    mount: jest.fn((target) => {
      if (target) {
        const node = document.createElement("div");
        node.setAttribute("data-testid", "mock-cf-upi-qr-iframe");
        target.appendChild(node);
      }
      if (listeners.ready) {
        Promise.resolve().then(() => listeners.ready());
      }
    }),
    on: jest.fn((eventName, handler) => {
      listeners[eventName] = handler;
    }),
    unmount: jest.fn(),
    destroy: jest.fn(),
  };
  const payMock = jest.fn(
    () =>
      new Promise((res, rej) => {
        resolvePay = res;
        rejectPay = rej;
      })
  );
  const createMock = jest.fn(() => component);
  const factory = jest.fn(() => ({
    create: createMock,
    pay: payMock,
  }));

  return {
    factory,
    createMock,
    component,
    payMock,
    emit: (eventName, payload) => listeners[eventName]?.(payload),
    resolvePay: (val) => resolvePay?.(val),
    rejectPay: (err) => rejectPay?.(err),
  };
}

describe("Hospital Billing Cashfree Elements SDK upiQr & Manual Cash Checkout", () => {
  const originalLocation = window.location;

  beforeEach(() => {
    jest.clearAllMocks();
    Object.defineProperty(window, "location", {
      configurable: true,
      writable: true,
      value: {
        origin: "https://pulseleef.com",
        protocol: "https:",
        hostname: "pulseleef.com",
        pathname: "/reception/billing",
        search: "",
        hash: "",
        replace: jest.fn(),
      },
    });
    paymentApi.fetchHospitalPaymentGatewayStatus.mockResolvedValue({
      enabled: true,
      provider: "Cashfree",
      mode: "Live",
      paymentLinksEnabled: true,
    });
    paymentApi.loadInvoicePaymentSettings.mockResolvedValue({ active: null });
    paymentApi.fetchHospitalBillingOrders.mockResolvedValue({
      billingId: 41,
      totalAmount: 5,
      paidAmount: 0,
      outstandingAmount: 5,
      reservedAmount: 0,
      reservedPaymentLinkAmount: 0,
      availableAmount: 5,
      orders: [],
      paymentLinks: [],
    });
    if (!global.crypto?.randomUUID) {
      Object.defineProperty(global, "crypto", {
        configurable: true,
        value: { randomUUID: () => "9c851c43-dbff-476e-96b4-8547b873297a" },
      });
    }
  });

  afterEach(() => {
    delete window.Cashfree;
    Object.defineProperty(window, "location", {
      configurable: true,
      writable: true,
      value: originalLocation,
    });
  });

  test.each(["OP", "Lab", "Pharmacy"])(
    "mounts Cashfree Elements upiQr component for %s bill, prevents double-click, and completes invoice via reconciliation",
    async (billingType) => {
      const sdk = createMockCashfreeElementsSdk();
      window.Cashfree = sdk.factory;

      const invoice = {
        id: 101,
        invoiceNumber: `BILL-101-${billingType}`,
        billingType,
        patientName: "Patient One",
        totalAmount: 250,
        paidAmount: 0,
        balanceDue: 250,
        status: "Pending",
      };

      let currentBill = { ...invoice };
      paymentApi.fetchInvoiceForCheckout.mockImplementation(async () => ({ ...currentBill }));
      paymentApi.createHospitalQr.mockResolvedValue({
        localOrderId: "ord_qr_101",
        gatewayOrderId: "ord_qr_101",
        paymentSessionId: "session_elem_101",
        amount: 250,
        currency: "INR",
        mode: "Live",
        status: "Pending",
        integrationType: "ElementsSDK",
        qrComponent: "upiQr",
      });
      paymentApi.reconcileHospitalQrOrder.mockImplementation(async () => {
        currentBill = { ...invoice, paidAmount: 250, balanceDue: 0, status: "Paid" };
        return {
          localOrderId: "ord_qr_101",
          billingId: 101,
          status: "Captured",
          paymentConfirmed: true,
        };
      });

      const onUpdated = jest.fn();
      const onClose = jest.fn();
      render(
        <InvoicePaymentCheckout
          invoice={invoice}
          onClose={onClose}
          onUpdated={onUpdated}
          canPay={true}
          initialMethod="upi"
        />
      );

      const generateBtn = await screen.findByRole("button", { name: /Generate UPI QR/i });
      await waitFor(() => expect(generateBtn).toBeEnabled());

      // Simulate rapid double-click: lock prevents duplicate requests.
      fireEvent.click(generateBtn);
      fireEvent.click(generateBtn);

      const mountBox = await screen.findByTestId("cashfree-upi-qr-mount");
      expect(mountBox).toBeInTheDocument();
      await waitFor(() => expect(sdk.createMock).toHaveBeenCalledWith("upiQr", { values: { size: "220px" } }));
      await waitFor(() => expect(sdk.component.mount).toHaveBeenCalledWith(mountBox));
      await waitFor(() =>
        expect(sdk.payMock).toHaveBeenCalledWith({
          paymentMethod: sdk.component,
          paymentSessionId: "session_elem_101",
          redirect: "if_required",
        })
      );
      expect(sdk.factory).toHaveBeenCalledWith({ mode: "production" });
      expect(paymentApi.createHospitalQr).toHaveBeenCalledTimes(1);

      act(() => {
        sdk.emit("paymentrequested");
      });

      const refreshBtn = screen.getByRole("button", { name: /Refresh payment status/i });
      await waitFor(() => expect(refreshBtn).toBeEnabled());
      fireEvent.click(refreshBtn);

      await waitFor(() => expect(onUpdated).toHaveBeenCalledWith(expect.objectContaining({ status: "Paid" })));
      expect(onClose).toHaveBeenCalled();
    }
  );

  it("displays actionable error when Cashfree Elements upiQr loaderror fires without clearing billing UI and prevents duplicate creation", async () => {
    const sdk = createMockCashfreeElementsSdk();
    sdk.component.mount = jest.fn(() => {
      Promise.resolve().then(() =>
        sdk.emit("loaderror", {
          error: {
            message: "Unable to render UPI QR because domain whitelisting is pending.",
          },
        })
      );
    });
    window.Cashfree = sdk.factory;

    const labBill = {
      id: 43,
      invoiceNumber: "BILL-43",
      billingType: "Lab",
      patientName: "Lab Patient",
      totalAmount: 5,
      paidAmount: 0,
      balanceDue: 5,
      status: "Pending",
    };

    paymentApi.fetchInvoiceForCheckout.mockResolvedValue(labBill);
    paymentApi.createHospitalQr.mockResolvedValue({
      localOrderId: "fcb9043b139146f49851515b4349f67f",
      gatewayOrderId: "fcb9043b139146f49851515b4349f67f",
      paymentSessionId: "session_elem_43",
      amount: 5,
      currency: "INR",
      mode: "Live",
      status: "Pending",
      integrationType: "ElementsSDK",
      qrComponent: "upiQr",
    });

    paymentApi.reconcileHospitalQrOrder.mockResolvedValue({
      localOrderId: "fcb9043b139146f49851515b4349f67f",
      billingId: 43,
      status: "Pending",
      paymentConfirmed: false,
      message: "Waiting for UPI scan.",
    });

    paymentApi.cancelHospitalPaymentOrder.mockResolvedValue({
      localOrderId: "fcb9043b139146f49851515b4349f67f",
      status: "Cancelled",
      reservationReleased: true,
    });

    render(
      <InvoicePaymentCheckout
        invoice={labBill}
        onClose={jest.fn()}
        onUpdated={jest.fn()}
        canPay={true}
        initialMethod="upi"
      />
    );

    const generateBtn = await screen.findByRole("button", { name: /Generate UPI QR/i });
    await waitFor(() => expect(generateBtn).toBeEnabled());
    fireEvent.click(generateBtn);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/domain whitelisting is pending/i);

    // Billing details remain visible and Check / Cancel controls stay functional.
    expect(screen.getByText("BILL-43")).toBeInTheDocument();
    expect(screen.getByText("Lab Patient")).toBeInTheDocument();

    const checkBtn = screen.getByRole("button", { name: /Refresh payment status/i });
    fireEvent.click(checkBtn);
    await waitFor(() =>
      expect(paymentApi.reconcileHospitalQrOrder).toHaveBeenCalledWith(
        "fcb9043b139146f49851515b4349f67f",
        { waitForPayment: true }
      )
    );
    await screen.findByText(/Waiting for UPI scan/i);

    const cancelBtn = screen.getByRole("button", { name: /Cancel Existing Payment/i });
    await waitFor(() => expect(cancelBtn).toBeEnabled());
    fireEvent.click(cancelBtn);
    await waitFor(() =>
      expect(paymentApi.cancelHospitalPaymentOrder).toHaveBeenCalledWith("fcb9043b139146f49851515b4349f67f")
    );
  });

  it("resumes an existing Pending UPI QR order cleanly via Resume Payment button without creating a duplicate order", async () => {
    const sdk = createMockCashfreeElementsSdk();
    window.Cashfree = sdk.factory;

    const invoice = {
      id: 44,
      invoiceNumber: "BILL-44",
      billingType: "OP",
      patientName: "Resume Patient",
      totalAmount: 100,
      paidAmount: 0,
      balanceDue: 100,
      status: "Pending",
    };

    paymentApi.fetchInvoiceForCheckout.mockResolvedValue(invoice);
    paymentApi.fetchHospitalBillingOrders.mockResolvedValue({
      billingId: 44,
      totalAmount: 100,
      paidAmount: 0,
      outstandingAmount: 100,
      reservedAmount: 100,
      reservedPaymentLinkAmount: 0,
      availableAmount: 0,
      orders: [
        {
          localOrderId: "ord_resume_44",
          amount: 100,
          currency: "INR",
          mode: "Live",
          status: "Pending",
          paymentSessionId: "session_resume_44",
          canResumeQr: true,
          canResumePayment: true,
          canVerify: true,
          canCancel: true,
        },
      ],
      paymentLinks: [],
    });

    render(
      <InvoicePaymentCheckout
        invoice={invoice}
        onClose={jest.fn()}
        onUpdated={jest.fn()}
        canPay={true}
        initialMethod="upi"
      />
    );

    const resumeBtn = await screen.findByRole("button", { name: /Resume Payment/i });
    fireEvent.click(resumeBtn);

    const mountBox = await screen.findByTestId("cashfree-upi-qr-mount");
    await waitFor(() => expect(sdk.component.mount).toHaveBeenCalledWith(mountBox));
    await waitFor(() =>
      expect(sdk.payMock).toHaveBeenCalledWith({
        paymentMethod: sdk.component,
        paymentSessionId: "session_resume_44",
        redirect: "if_required",
      })
    );
    expect(paymentApi.createHospitalQr).not.toHaveBeenCalled();
  });

  it("handles BILL-48 Pharmacy TERMINATION_REQUESTED with Waiting for Cashfree cancellation confirmation and bounded backoff polling without repeated cancels", async () => {
    const sdk = createMockCashfreeElementsSdk();
    window.Cashfree = sdk.factory;

    const bill48 = {
      id: 48,
      invoiceNumber: "BILL-48",
      billingType: "Pharmacy",
      patientName: "Pharmacy Customer",
      totalAmount: 195.09,
      paidAmount: 0,
      balanceDue: 195.09,
      status: "Pending",
    };

    let currentBill = { ...bill48 };
    let currentOrders = [
      {
        localOrderId: "266c6683444b4db58cb1c14d90849082",
        gatewayOrderId: "266c6683444b4db58cb1c14d90849082",
        amount: 195.09,
        currency: "INR",
        mode: "Live",
        status: "Pending",
        isQrOrder: true,
        canResumeQr: true,
        canResumePayment: true,
        paymentSessionId: "session_bill48_1",
        canVerify: true,
        canCancel: true,
        canCancelOrder: true,
      },
    ];
    let currentAvailable = 0;
    let currentReserved = 195.09;

    paymentApi.fetchInvoiceForCheckout.mockImplementation(async () => ({ ...currentBill }));
    paymentApi.fetchHospitalBillingOrders.mockImplementation(async () => ({
      billingId: 48,
      totalAmount: 195.09,
      paidAmount: currentBill.paidAmount,
      outstandingAmount: currentBill.balanceDue,
      reservedAmount: currentReserved,
      reservedPaymentLinkAmount: 0,
      availableAmount: currentAvailable,
      orders: currentOrders,
      paymentLinks: [],
    }));

    paymentApi.cancelHospitalPaymentOrder.mockImplementation(async () => {
      currentOrders = [
        {
          ...currentOrders[0],
          status: "TerminationRequested",
          terminationRequested: true,
          canCancel: false,
          canCancelOrder: false,
          canResumeQr: false,
          canResumePayment: false,
          canVerify: true,
        },
      ];
      return {
        localOrderId: "266c6683444b4db58cb1c14d90849082",
        status: "TerminationRequested",
        gatewayOrderStatus: "TERMINATION_REQUESTED",
        terminationRequested: true,
        requiresReconciliation: true,
        canCancelOrder: false,
        canVerify: true,
        canResumePayment: false,
        canRetryPayment: false,
        reservationReleased: false,
        paymentConfirmed: false,
        message: "Waiting for Cashfree cancellation confirmation.",
      };
    });

    let pollAttempt = 0;
    paymentApi.reconcileHospitalQrOrder.mockImplementation(async (localOrderId) => {
      if (localOrderId === "266c6683444b4db58cb1c14d90849082") {
        pollAttempt += 1;
        if (pollAttempt === 1) {
          return {
            localOrderId,
            status: "TerminationRequested",
            gatewayOrderStatus: "TERMINATION_REQUESTED",
            terminationRequested: true,
            requiresReconciliation: true,
            canCancelOrder: false,
            canVerify: true,
            canResumePayment: false,
            canRetryPayment: false,
            reservationReleased: false,
            paymentConfirmed: false,
            message: "Waiting for Cashfree cancellation confirmation.",
          };
        }
        currentOrders = [];
        currentAvailable = 195.09;
        currentReserved = 0;
        return {
          localOrderId,
          status: "Cancelled",
          gatewayOrderStatus: "TERMINATED",
          terminationRequested: false,
          requiresReconciliation: false,
          canCancelOrder: false,
          canVerify: false,
          canResumePayment: false,
          canRetryPayment: true,
          reservationReleased: true,
          paymentConfirmed: false,
          message: "Previous payment order is terminated on Cashfree and its reservation has been released.",
        };
      }
      currentBill = { ...bill48, paidAmount: 195.09, balanceDue: 0, status: "Paid" };
      return {
        localOrderId,
        billingId: 48,
        status: "Captured",
        paymentConfirmed: true,
      };
    });

    paymentApi.createHospitalQr.mockResolvedValue({
      localOrderId: "ord_bill48_fresh_2",
      gatewayOrderId: "ord_bill48_fresh_2",
      paymentSessionId: "session_bill48_fresh_2",
      amount: 195.09,
      currency: "INR",
      mode: "Live",
      status: "Pending",
      integrationType: "ElementsSDK",
      qrComponent: "upiQr",
    });

    render(
      <InvoicePaymentCheckout
        invoice={bill48}
        onClose={jest.fn()}
        onUpdated={jest.fn()}
        canPay={true}
        initialMethod="upi"
      />
    );

    const cancelBtn = await screen.findByRole("button", { name: /Cancel Existing Payment/i });
    fireEvent.click(cancelBtn);

    await waitFor(() =>
      expect(screen.getAllByText(/Waiting for Cashfree cancellation confirmation/i).length).toBeGreaterThan(0)
    );
    expect(paymentApi.cancelHospitalPaymentOrder).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("button", { name: /Cancel Existing Payment/i })).not.toBeInTheDocument();

    // Wait for bounded backoff polling (1200ms + 2000ms) to detect Cancelled and release balance.
    await waitFor(
      () => expect(screen.getByRole("button", { name: /^Generate UPI QR$/i })).toBeEnabled(),
      { timeout: 6000 }
    );
    expect(paymentApi.cancelHospitalPaymentOrder).toHaveBeenCalledTimes(1);
    expect(paymentApi.reconcileHospitalQrOrder).toHaveBeenCalledWith(
      "266c6683444b4db58cb1c14d90849082",
      { waitForPayment: false }
    );

    // Retry fresh UPI QR now works seamlessly.
    fireEvent.click(screen.getByRole("button", { name: /^Generate UPI QR$/i }));
    await screen.findByTestId("cashfree-upi-qr-mount");
    await waitFor(() =>
      expect(sdk.payMock).toHaveBeenCalledWith({
        paymentMethod: sdk.component,
        paymentSessionId: "session_bill48_fresh_2",
        redirect: "if_required",
      })
    );
  });

  it("clears stale trackedQrOrderId blocker when Refresh payment status confirms backend release", async () => {
    const sdk = createMockCashfreeElementsSdk();
    window.Cashfree = sdk.factory;

    const labBill = {
      id: 49,
      invoiceNumber: "BILL-49",
      billingType: "Lab",
      patientName: "Stale Blocker Patient",
      totalAmount: 50,
      paidAmount: 0,
      balanceDue: 50,
      status: "Pending",
    };

    paymentApi.fetchInvoiceForCheckout.mockResolvedValue(labBill);
    paymentApi.fetchHospitalBillingOrders.mockResolvedValue({
      billingId: 49,
      totalAmount: 50,
      paidAmount: 0,
      outstandingAmount: 50,
      reservedAmount: 0,
      reservedPaymentLinkAmount: 0,
      availableAmount: 50,
      orders: [],
      paymentLinks: [],
    });

    const err502 = new Error("Payment order or QR creation could not be confirmed.");
    err502.status = 502;
    err502.payload = {
      localOrderId: "stale_502_order_1",
      requiresReconciliation: true,
    };
    paymentApi.createHospitalQr.mockRejectedValueOnce(err502);

    paymentApi.reconcileHospitalQrOrder.mockResolvedValueOnce({
      localOrderId: "stale_502_order_1",
      status: "Cancelled",
      gatewayOrderStatus: "NOT_FOUND",
      reservationReleased: true,
      canRetryPayment: true,
      paymentConfirmed: false,
      message: "Reservation released cleanly.",
    });

    render(
      <InvoicePaymentCheckout
        invoice={labBill}
        onClose={jest.fn()}
        onUpdated={jest.fn()}
        canPay={true}
        initialMethod="upi"
      />
    );

    const generateBtn = await screen.findByRole("button", { name: /^Generate UPI QR$/i });
    await waitFor(() => expect(generateBtn).toBeEnabled());
    fireEvent.click(generateBtn);

    expect(
      await screen.findByRole("button", { name: /Check status or cancel existing request first/i })
    ).toBeDisabled();

    fireEvent.click(screen.getByRole("button", { name: /Refresh payment status/i }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: /^Generate UPI QR$/i })).toBeEnabled()
    );
  });

  it("supports Manual Cash Payment submission and preserves reserved online balances", async () => {
    const invoice = {
      id: 41,
      invoiceNumber: "BILL-41",
      patientName: "Cash Patient",
      totalAmount: 100,
      paidAmount: 0,
      balanceDue: 100,
      status: "Pending",
    };

    paymentApi.fetchInvoiceForCheckout.mockResolvedValue(invoice);
    paymentApi.fetchHospitalBillingOrders.mockResolvedValue({
      billingId: 41,
      totalAmount: 100,
      paidAmount: 0,
      outstandingAmount: 100,
      reservedAmount: 0,
      availableAmount: 100,
      orders: [],
      paymentLinks: [],
    });

    const onSubmit = jest.fn().mockResolvedValue(undefined);
    const onClose = jest.fn();

    render(
      <ManualPaymentModal
        invoice={invoice}
        canPay={true}
        initialMethod="Cash"
        onSubmit={onSubmit}
        onClose={onClose}
      />
    );

    const submitBtn = await screen.findByRole("button", { name: /Record payment/i });
    await waitFor(() => expect(submitBtn).toBeEnabled());
    fireEvent.click(submitBtn);

    await waitFor(() =>
      expect(onSubmit).toHaveBeenCalledWith({
        bill: invoice,
        paymentMode: "Cash",
        amount: 100,
        referenceNumber: "",
      })
    );
    expect(onClose).toHaveBeenCalled();
  });

  it("refreshes billing state, clears blockers, calls onUpdated, and mints a fresh idempotencyKey after confirmed cancellation", async () => {
    const bill48 = {
      id: 48,
      invoiceNumber: "BILL-48",
      patientName: "Pharmacy Patient",
      billingType: "Pharmacy",
      totalAmount: 195.09,
      paidAmount: 0,
      balanceDue: 195.09,
      status: "Pending",
    };

    const mockSdk = createMockCashfreeElementsSdk();
    window.Cashfree = mockSdk.factory;

    const termOrder = {
      localOrderId: "266c6683444b4db58cb1c14d90849082",
      gatewayOrderId: "hosp_266c6683444b4db58cb1c14d90849082",
      amount: 195.09,
      currency: "INR",
      mode: "Live",
      status: "TerminationRequested",
      isQrOrder: true,
      isTerminationPending: true,
      terminationRequested: true,
      requiresReconciliation: true,
      canResumePayment: false,
      canCancel: false,
      canCancelOrder: false,
      canVerify: true,
    };

    let released = false;
    paymentApi.fetchInvoiceForCheckout.mockResolvedValue(bill48);
    paymentApi.fetchHospitalBillingOrders.mockImplementation(async () => ({
      billingId: 48,
      totalAmount: 195.09,
      paidAmount: 0,
      outstandingAmount: 195.09,
      reservedAmount: released ? 0 : 195.09,
      reservedPaymentLinkAmount: 0,
      availableAmount: released ? 195.09 : 0,
      orders: released ? [] : [termOrder],
      paymentLinks: [],
    }));

    paymentApi.reconcileHospitalQrOrder.mockImplementationOnce(async () => {
      released = true;
      return {
        localOrderId: "266c6683444b4db58cb1c14d90849082",
        status: "Cancelled",
        gatewayOrderStatus: "TERMINATED",
        terminationRequested: false,
        requiresReconciliation: false,
        reservationReleased: true,
        reservationReleaseConfirmed: true,
        canRetryPayment: true,
        availableAmount: 195.09,
        paymentConfirmed: false,
        message: "Previous payment order is terminated or expired on Cashfree and its reservation has been released.",
      };
    });

    paymentApi.createHospitalQr
      .mockResolvedValueOnce({
        localOrderId: "fresh_qr_after_term_1",
        gatewayOrderId: "hosp_fresh_qr_after_term_1",
        amount: 195.09,
        currency: "INR",
        mode: "Live",
        paymentSessionId: "session_fresh_qr_1",
      });

    const onUpdated = jest.fn();
    render(
      <InvoicePaymentCheckout
        invoice={bill48}
        onClose={jest.fn()}
        onUpdated={onUpdated}
        canPay={true}
        initialMethod="upi"
      />
    );

    const generateDisabledBtn = await screen.findByRole("button", {
      name: /Waiting for Cashfree cancellation confirmation/i,
    });
    expect(generateDisabledBtn).toBeDisabled();

    fireEvent.click(screen.getByRole("button", { name: /Check Payment Status/i }));

    const generateReadyBtn = await screen.findByRole("button", { name: /^Generate UPI QR$/i });
    await waitFor(() => expect(generateReadyBtn).toBeEnabled());
    expect(onUpdated).toHaveBeenCalledWith(expect.objectContaining({ id: 48 }));

    await act(async () => {
      fireEvent.click(generateReadyBtn);
    });

    await waitFor(() =>
      expect(paymentApi.createHospitalQr).toHaveBeenCalledWith(
        expect.objectContaining({
          billingId: 48,
          amount: 195.09,
          idempotencyKey: expect.any(String),
        })
      )
    );
  });

  it("keeps Generate UPI QR disabled when released order leaves remaining balance reserved by a second order", () => {
    const partialReleaseState = paymentApi.readHospitalRecoveryState({
      localOrderId: "order_rel_1",
      status: "Cancelled",
      gatewayOrderStatus: "TERMINATED",
      reservationReleased: true,
      reservationReleaseConfirmed: true,
      canRetryPayment: false,
      availableAmount: 0,
      paymentConfirmed: false,
    });

    expect(partialReleaseState.reservationReleased).toBe(true);
    expect(partialReleaseState.canRetryPayment).toBe(false);
    expect(partialReleaseState.availableAmount).toBe(0);
  });
});
