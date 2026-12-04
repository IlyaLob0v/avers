namespace Avers.Contracts;

/// <summary>
/// Правка договора, примечания и льготы в карточке. Пустой <c>ContractHolder</c> — договор с самим абонентом,
/// пустая льгота — «не применяется», пустой <c>LegalEntity</c> — клиент физлицо. Запрос заменяет все поля целиком.
/// </summary>
public sealed record UpdateContractRequest(
    string? ContractNumber,
    DateOnly? ContractDate,
    DateOnly? ContractTerminated,
    string? ContractHolder,
    string? Notes,
    string? Benefit = null,
    LegalEntityRequest? LegalEntity = null,
    SubscriberIdentityRequest? Identity = null,
    long CardRevision = 0);

/// <summary>Редактируемые данные абонента; отсутствие блока в запросе сохраняет прежние значения.</summary>
public sealed record SubscriberIdentityRequest(string? LastName, string? FirstName, string? Patronymic,
    string? Phone, string? Account, string? PzhreuIndex, string? PzhreuAccount, string? OekAccount);

/// <summary>Реквизиты клиента — юридического лица. Любое поле можно оставить пустым.</summary>
public sealed record LegalEntityRequest(string? Inn, string? Kpp, string? Ogrn, string? Address, string? Director);

/// <summary>Судебное дело должника. Запрос заменяет все поля целиком.</summary>
public sealed record CourtCaseRequest(
    string? OrderNumber,
    DateOnly OrderDate,
    string? Court,
    decimal Amount,
    string? Status,
    decimal StateDuty,
    string? WritSentTo,
    DateOnly? WritSentDate,
    string? Receipts,
    string? Notes,
    long Revision = 0);

/// <summary>Новая квартира в доме: абонент, договор и тариф, по которому начисляются месяцы текущего года.</summary>
public sealed record NewApartmentRequest(
    int HouseId,
    string? Section,
    string? Apartment,
    string? Account,
    string? LastName,
    string? FirstName,
    string? Patronymic,
    string? Phone,
    string? ContractNumber,
    DateOnly? ContractDate,
    decimal Tariff);

/// <summary>Через сколько месяцев без оплаты карточка подсвечивается жёлтым.</summary>
public sealed record PaymentWarningSettings(int Months);

/// <summary>С какой суммы оплату надо подтвердить.</summary>
public sealed record PaymentConfirmSettings(decimal From);

/// <summary>Новый тариф с месяца: без дома и абонента — всем, иначе дому или одной квартире.</summary>
public sealed record TariffChangeRequest(int Year, int Month, decimal Tariff, int? HouseId, int? SubscriberId);

/// <summary>Сколько неоплаченных месяцев получили новый тариф.</summary>
public sealed record TariffChangeResult(int Months);

/// <summary>Сколько абонентов получили начисления на открытый год.</summary>
public sealed record OpenYearResult(int Subscribers);

/// <summary>
/// Паспорт дома: техника СКПТ, примечания и неустранённая неисправность. Запрос заменяет все поля целиком;
/// <see cref="Organization"/> = null — сведения об обслуживающей организации не меняются.
/// </summary>
public sealed record HousePassportRequest(
    string? Antennas,
    string? AerialCables,
    string? Amplifiers,
    string? PowerSupplies,
    string? TechFloorKey,
    string? OtherNotes,
    string? OpenFault = null,
    string? OpenFaultReason = null,
    DateOnly? OpenFaultPlannedFix = null,
    HouseOrganizationRequest? Organization = null,
    long Revision = 0,
    long OrganizationRevision = 0);

/// <summary>Обслуживающая организация дома и филиал; общие для всех домов этой организации.</summary>
public sealed record HouseOrganizationRequest(
    string? Name,
    string? Branch,
    string? Address,
    string? Phones,
    string? HeadName,
    string? EngineerName);

/// <summary>Новая схема СКПТ дома: название и картинка JPG или PNG.</summary>
public sealed record AddSchemeRequest(string Name, byte[] Content);

/// <summary>Новая картинка для существующей схемы.</summary>
public sealed record SchemeFileRequest(byte[] Content);

/// <summary>Новое название схемы.</summary>
public sealed record RenameSchemeRequest(string Name);

/// <summary>Новый скан документа абонента: вид (договор, решение суда…), название и файл PDF, JPG или PNG.</summary>
public sealed record AddDocumentRequest(string Kind, string Name, byte[] Content);
