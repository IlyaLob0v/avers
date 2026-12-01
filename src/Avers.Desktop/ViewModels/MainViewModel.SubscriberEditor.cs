using Avers.Contracts;
using Avers.Data;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Avers.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty] private string _editSubscriberLastName = "";
    [ObservableProperty] private string _editSubscriberFirstName = "";
    [ObservableProperty] private string _editSubscriberPatronymic = "";
    [ObservableProperty] private string _editSubscriberPhone = "";
    [ObservableProperty] private string _editSubscriberAccount = "";
    [ObservableProperty] private string _editSubscriberPzhreuIndex = "";
    [ObservableProperty] private string _editSubscriberPzhreuAccount = "";
    [ObservableProperty] private string _editSubscriberOekAccount = "";
    [ObservableProperty] private string _paymentDate = "";
    [ObservableProperty] private string _paymentPayerName = "";
    [ObservableProperty] private string _paymentSource = Payments.DefaultSource;
    private SubscriberIdentityRequest? _subscriberIdentityBaseline;

    internal bool HasSubscriberIdentityEdits => SelectedSubscriber is not null && _subscriberIdentityBaseline is not null
        && CaptureSubscriberIdentity() != _subscriberIdentityBaseline;
    internal bool HasPaymentDetailsEdits => SelectedSubscriber is not null && (!string.IsNullOrWhiteSpace(PaymentPayerName)
        || PaymentSource != Payments.DefaultSource || PaymentDate != _today.ToString("dd.MM.yyyy"));

    private SubscriberIdentityRequest CaptureSubscriberIdentity() => new(EditSubscriberLastName, EditSubscriberFirstName,
        EditSubscriberPatronymic, EditSubscriberPhone, EditSubscriberAccount, EditSubscriberPzhreuIndex,
        EditSubscriberPzhreuAccount, EditSubscriberOekAccount);

    private void BindSubscriberIdentityEditors()
    {
        var subscriber = SelectedSubscriber;
        EditSubscriberLastName = subscriber?.LastName ?? "";
        EditSubscriberFirstName = subscriber?.FirstName ?? "";
        EditSubscriberPatronymic = subscriber?.Patronymic ?? "";
        EditSubscriberPhone = subscriber?.Phone ?? "";
        EditSubscriberAccount = subscriber?.Account ?? "";
        EditSubscriberPzhreuIndex = subscriber?.PzhreuIndex ?? "";
        EditSubscriberPzhreuAccount = subscriber?.PzhreuAccount ?? "";
        EditSubscriberOekAccount = subscriber?.OekAccount ?? "";
        _subscriberIdentityBaseline = CaptureSubscriberIdentity();
    }

    internal void DiscardSubscriberIdentityEdits() => BindSubscriberIdentityEditors();

    internal void ResetPaymentDetails()
    {
        PaymentDate = _today.ToString("dd.MM.yyyy");
        PaymentPayerName = "";
        PaymentSource = Payments.DefaultSource;
    }

    partial void OnSelectedCardPaymentChanged(CardPaymentRow? value)
    {
        OnPropertyChanged(nameof(ToPayText));
        OnPropertyChanged(nameof(PaymentTargetHint));
    }

    public string PaymentTargetHint => SelectedCardPayment is { Payment: var payment }
        ? $"Период оплаты: {payment.Month:00}.{payment.Year}. " + (payment.Amount is null
            ? "Один платёж на месяц; доплата за закрытый месяц пока недоступна."
            : "Этот месяц уже оплачен. Выберите неоплаченный месяц; повторную оплату программа не запишет.")
        : "Выберите год и месяц начисления. Исторический архив JACK доступен только для сверки.";
}
