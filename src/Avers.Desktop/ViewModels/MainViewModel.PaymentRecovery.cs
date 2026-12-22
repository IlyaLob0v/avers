using Avers.Contracts;
using Avers.Desktop.Data;
using Avers.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Avers.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty]
    private bool _requiresPaymentCheck;

    private void CheckPendingPayment()
    {
        RequiresPaymentCheck = false;
        if (!CanEditCard || User is not { } user || SelectedSubscriber is not { } subscriber ||
            _store.PaymentJournal is not { } journal) return;
        try
        {
            _paymentsAwaitingConfirmation.TryGetValue((user.Id, subscriber.Id), out var request);
            RequiresPaymentCheck = journal.Find(subscriber.Id) != request?.OperationId;
        }
        catch (StoreException e)
        {
            RequiresPaymentCheck = true;
            PaymentStatus = e.Message;
        }
    }

    private string FinishPayment(PaymentJournal? journal, int subscriberId, Guid operationId)
    {
        try
        {
            journal?.Finish(subscriberId, operationId);
            if (SelectedSubscriber?.Id == subscriberId) CheckPendingPayment();
            return "";
        }
        catch (StoreException e)
        {
            if (SelectedSubscriber?.Id == subscriberId) RequiresPaymentCheck = true;
            return " " + e.Message;
        }
    }

    private async Task ResolvePendingPayment(PaymentJournal journal, AppUser user, int subscriberId, Guid? id)
    {
        RequiresPaymentCheck = true;
        BeginWrite();
        try
        {
            var message = "Операцию уже проверили в другом окне. Сверьте оплаты в карточке.";
            if (id is { } operationId)
            {
                var result = await journal.ResolveAsync(subscriberId, operationId);
                message = result switch
                {
                    { Outcome: PaymentOutcome.Applied, Payment: { Amount: { } amount, Month: >= 1 and <= 12 } p }
                        => $"Оплата подтверждена: {amount:N2} ₽ за {Months[p.Month - 1]} {p.Year}. Повторно деньги не внесены.",
                    { Outcome: PaymentOutcome.NotRecorded, Payment: null }
                        => "Оплата не была записана. Проверьте месяц и сумму, затем внесите оплату заново.",
                    { Outcome: PaymentOutcome.Changed, Payment: null }
                        => "Прежняя оплата отменена или изменена. Сверьте журнал перед новой оплатой.",
                    _ => throw new StoreException("Сервер не подтвердил результат. Повторите проверку.")
                };
            }
            if (User != user || SelectedSubscriber?.Id != subscriberId) return;
            await ShowHouseAsync(subscriberId, afterPayment: true);
            if (User != user || SelectedSubscriber?.Id != subscriberId) return;
            if (id is { } completed) message += FinishPayment(journal, subscriberId, completed);
            else CheckPendingPayment();
            PaymentStatus = Status = message;
        }
        catch (StoreException e)
        {
            if (User != user || SelectedSubscriber?.Id != subscriberId) return;
            RequiresPaymentCheck = true;
            PaymentStatus = Status = $"Проверка не завершена. Новая оплата не отправлена. {e.Message}";
        }
        finally { EndWrite(); }
    }
}
