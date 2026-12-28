using Avers.Contracts;
using Avers.Domain;

namespace Avers.Desktop.ViewModels;

public sealed partial class PhonebookViewModel
{
    private HouseRequest? _houseBaseline;
    private OrganizationRequest? _organizationBaseline;
    private MaterialRequest? _materialBaseline;
    private MechanicRequest? _mechanicBaseline;
    private string _streetBaseline = "";

    internal bool HasStreetDraft => StreetName != _streetBaseline;
    internal bool HasHouseDraft => EditHouse is { } h && (h.Id == 0 || HouseValues(h) != _houseBaseline);
    internal bool HasEdits => HasStreetDraft || HasHouseDraft
        || EditOrganization is { } o && (o.Id == 0 || OrganizationValues(o) != _organizationBaseline)
        || EditMaterial is { } m && (m.Id == 0 || MaterialValues(m) != _materialBaseline)
        || EditMechanic is { } mechanic && (mechanic.Id == 0 || MechanicValues(mechanic) != _mechanicBaseline);

    public Organization? SelectedOrganization
    {
        get => _selectedOrganization;
        set
        {
            if (ReferenceEquals(value, _selectedOrganization)) return;
            if (shell.IsReloading) { SetProperty(ref _selectedOrganization, value); return; }
            if (!shell.TryLeaveEdits(() => { SelectedOrganization = value; return Task.CompletedTask; }))
            { OnPropertyChanged(); return; }
            SetProperty(ref _selectedOrganization, value);
            EditOrganization = Copy(value);
        }
    }

    public Material? SelectedMaterial
    {
        get => _selectedMaterial;
        set
        {
            if (ReferenceEquals(value, _selectedMaterial)) return;
            if (shell.IsReloading) { SetProperty(ref _selectedMaterial, value); return; }
            if (!shell.TryLeaveEdits(() => { SelectedMaterial = value; return Task.CompletedTask; }))
            { OnPropertyChanged(); return; }
            SetProperty(ref _selectedMaterial, value);
            EditMaterial = Copy(value);
        }
    }

    public Mechanic? SelectedMechanic
    {
        get => _selectedMechanic;
        set
        {
            if (ReferenceEquals(value, _selectedMechanic)) return;
            if (shell.IsReloading) { SetProperty(ref _selectedMechanic, value); return; }
            if (!shell.TryLeaveEdits(() => { SelectedMechanic = value; return Task.CompletedTask; }))
            { OnPropertyChanged(); return; }
            SetProperty(ref _selectedMechanic, value);
            EditMechanic = Copy(value);
        }
    }

    internal void BindHouse(House? house)
    {
        if (shell.IsReloading && HasHouseDraft) return;
        EditHouse = house is null ? null : new House
        {
            Id = house.Id,
            Revision = house.Revision,
            StreetId = house.StreetId,
            Street = house.Street,
            Number = house.Number,
            PzhreuIndex = house.PzhreuIndex,
            PzhreuAccount = house.PzhreuAccount,
            Floors = house.Floors,
            Entrances = house.Entrances,
            Risers = house.Risers,
            Apartments = house.Apartments,
            Zone = house.Zone,
            Serviced = house.Serviced,
            OrganizationId = house.OrganizationId,
            Organization = house.Organization
        };
    }

    internal void BindStreet(Street? street)
    {
        if (shell.IsReloading && HasStreetDraft) return;
        StreetName = _streetBaseline = street?.Name ?? "";
    }

    internal void RefreshEntries()
    {
        var organizationDirty = EditOrganization is { } o && (o.Id == 0 || OrganizationValues(o) != _organizationBaseline);
        var materialDirty = EditMaterial is { } m && (m.Id == 0 || MaterialValues(m) != _materialBaseline);
        var mechanicDirty = EditMechanic is { } mechanic && (mechanic.Id == 0 || MechanicValues(mechanic) != _mechanicBaseline);
        _selectedOrganization = Organizations.FirstOrDefault(o => o.Id == EditOrganization?.Id);
        _selectedMaterial = shell.Materials.FirstOrDefault(m => m.Id == EditMaterial?.Id);
        _selectedMechanic = shell.Mechanics.FirstOrDefault(m => m.Id == EditMechanic?.Id);
        if (!organizationDirty) EditOrganization = Copy(_selectedOrganization);
        if (!materialDirty) EditMaterial = Copy(_selectedMaterial);
        if (!mechanicDirty) EditMechanic = Copy(_selectedMechanic);
        OnPropertyChanged(nameof(SelectedOrganization));
        OnPropertyChanged(nameof(SelectedMaterial));
        OnPropertyChanged(nameof(SelectedMechanic));
    }

    internal void DiscardEdits()
    {
        StreetName = _streetBaseline = shell.SelectedStreet?.Name ?? "";
        BindHouse(shell.SelectedHouse);
        EditOrganization = Copy(Organizations.FirstOrDefault(o => o.Id == _selectedOrganization?.Id));
        EditMaterial = Copy(shell.Materials.FirstOrDefault(m => m.Id == _selectedMaterial?.Id));
        EditMechanic = Copy(shell.Mechanics.FirstOrDefault(m => m.Id == _selectedMechanic?.Id));
    }

    partial void OnEditOrganizationChanged(Organization? value)
    {
        _organizationBaseline = value is null ? null : OrganizationValues(value);
        SaveOrganizationCommand.NotifyCanExecuteChanged();
    }
    partial void OnEditMaterialChanged(Material? value)
    {
        _materialBaseline = value is null ? null : MaterialValues(value);
        SaveMaterialCommand.NotifyCanExecuteChanged();
    }
    partial void OnEditMechanicChanged(Mechanic? value)
    {
        _mechanicBaseline = value is null ? null : MechanicValues(value);
        SaveMechanicCommand.NotifyCanExecuteChanged();
    }

    private bool CanSaveHouse() => CanEditPhonebook && EditHouse is not null;
    private bool CanSaveOrganization() => CanEditPhonebook && EditOrganization is not null;
    private bool CanSaveMaterial() => CanEditPhonebook && EditMaterial is not null;
    private bool CanSaveMechanic() => CanEditPhonebook && EditMechanic is not null;

    private static HouseRequest HouseValues(House h) => new(h.StreetId, h.Number, h.PzhreuIndex,
        h.PzhreuAccount, h.Floors, h.Entrances, h.Risers, h.Apartments, h.Zone, h.OrganizationId, h.Serviced, h.Revision);
    private static OrganizationRequest OrganizationValues(Organization o) => new(o.Name, o.Branch, o.Address,
        o.Phones, o.HeadName, o.HeadPhone, o.EngineerName, o.EngineerPhone, o.Revision);
    private static MaterialRequest MaterialValues(Material m) => new(m.Name, m.Unit);
    private static MechanicRequest MechanicValues(Mechanic m) => new(m.FullName, m.Position, m.Phone, m.Address);

    private static Organization? Copy(Organization? o) => o is null ? null : new Organization
    {
        Id = o.Id,
        Revision = o.Revision,
        Name = o.Name,
        Branch = o.Branch,
        Address = o.Address,
        Phones = o.Phones,
        HeadName = o.HeadName,
        HeadPhone = o.HeadPhone,
        EngineerName = o.EngineerName,
        EngineerPhone = o.EngineerPhone
    };
    private static Material? Copy(Material? m) => m is null ? null : new Material { Id = m.Id, Name = m.Name, Unit = m.Unit };
    private static Mechanic? Copy(Mechanic? m) => m is null ? null : new Mechanic
    { Id = m.Id, FullName = m.FullName, Position = m.Position, Phone = m.Phone, Address = m.Address };
}
