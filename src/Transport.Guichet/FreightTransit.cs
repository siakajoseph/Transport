using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Transport.Guichet;

public partial class MainWindow
{
    public record FreightStop(int TripId,int Stop,string Name,DateTime Departure)
    {
        public string Description=>$"Voyage {TripId} · {Departure.ToUniversalTime():dd/MM HH:mm} · {Name}";
    }
    private record ParcelState(string State,long Due,string Recipient,long Storage);

    private async void FreightTransitOpened(object sender,RoutedEventArgs e)=>await Run(async ()=>{
        TransitStop.ItemsSource=await api.GetFromJsonAsync<FreightStop[]>("api/fret/arrets");
        TransitStop.SelectedIndex=-1;
        TransitStatus.Text="Sélectionner le voyage et l’arrêt physique de contrôle.";
    });

    public record DestinationParcel(Guid Reference, DateTime? ArrivedAt, int Grams, long Due, long Storage, bool ReturnReview)
    {
        public string Description => $"{(ArrivedAt.HasValue ? "À retirer" : "Attendu")} · {Reference} · {Grams / 1000m:0.###} kg · Port dû : {Due:N0} · Magasinage : {Storage:N0} FCFA{(ReturnReview ? " · Retour à examiner" : "")}";
    }

    private void DestinationStopChanged(object sender, SelectionChangedEventArgs e)
    {
        DestinationRows.ItemsSource = null;
        DestinationSummary.Text = "";
    }

    private async Task RefreshDestination()
    {
        DestinationRows.ItemsSource = null;
        DestinationSummary.Text = "";
        if (TransitStop.SelectedItem is not FreightStop point)
        {
            DestinationSummary.Text = "Sélectionner le voyage et l’arrêt.";
            return;
        }
        var parcels = await api.GetFromJsonAsync<DestinationParcel[]>(
            $"api/fret/destination?tripId={point.TripId}&stop={point.Stop}") ?? [];
        DestinationRows.ItemsSource = parcels;
        var waiting = parcels.Where(p => p.ArrivedAt.HasValue).ToList();
        DestinationSummary.Text = $"{parcels.Length - waiting.Count} attendu(s) · {waiting.Count} en attente de retrait · Port dû sur les colis à retirer : {waiting.Sum(p => p.Due):N0} FCFA · Magasinage : {waiting.Sum(p => p.Storage):N0} FCFA.";
    }

    private async void ReadDestination(object sender, RoutedEventArgs e) => await Run(RefreshDestination);

    private async Task<ParcelState?> InspectParcel(Guid id)
    {
        TransitStatus.Text="";
        using var response=await api.GetAsync($"api/fret/dossiers/{id}/etat");
        if(!response.IsSuccessStatusCode){TransitStatus.Text=await ErrorText(response);return null;}
        var state=await response.Content.ReadFromJsonAsync<ParcelState>();
        if(state is not null) TransitStatus.Text=$"{state.State} · Destinataire : {state.Recipient} · Total dû : {state.Due:N0} FCFA dont magasinage : {state.Storage:N0} FCFA.";
        return state;
    }

    private bool ParcelReference(out Guid id)
    {
        if(Guid.TryParse(TransitRef.Text.Trim(),out id)) return true;
        TransitStatus.Text="Référence de colis invalide.";
        return false;
    }

    private async void InspectTransit(object sender,RoutedEventArgs e)=>await Run(async ()=>{
        if(ParcelReference(out var id)) await InspectParcel(id);
    });
    private async void LoadParcel(object sender,RoutedEventArgs e)=>await ChangeParcel("charger");
    private async void ArriveParcel(object sender,RoutedEventArgs e)=>await ChangeParcel("arriver");

    private Task ChangeParcel(string action)=>Run(async ()=>{
        if(!ParcelReference(out var id)) return;
        if(TransitStop.SelectedItem is not FreightStop point){TransitStatus.Text="Sélectionner le voyage et l’arrêt.";return;}
        using var reply=await api.PostAsJsonAsync($"api/fret/dossiers/{id}/mouvements/{action}",new {point.TripId,point.Stop,agent=Agent});
        if(!reply.IsSuccessStatusCode){TransitStatus.Text=await ErrorText(reply);return;}
        await InspectParcel(id);
        if (action == "arriver") await RefreshDestination();
    });

    private record HandoverReceipt(Guid Reference, string Company, string Destination, string Recipient,
        DateTime HandedAt, long Collected, long Storage);

    private async void PrintHandoverReceipt(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!ParcelReference(out var id)) return;
        using var response = await api.GetAsync($"api/fret/dossiers/{id}/recu-retrait");
        if (!response.IsSuccessStatusCode) { TransitStatus.Text = await ErrorText(response); return; }
        var receipt = await response.Content.ReadFromJsonAsync<HandoverReceipt>();
        if (receipt is null || !Guid.TryParse(TransitRef.Text.Trim(), out var current) || current != receipt.Reference) return;
        var dialog = new PrintDialog();
        if (dialog.ShowDialog() != true) return;
        var page = new FlowDocument { PageWidth = dialog.PrintableAreaWidth, ColumnWidth = dialog.PrintableAreaWidth,
            PagePadding = new Thickness(12), FontSize = 13 };
        page.Blocks.Add(new Paragraph(new Bold(new Run(receipt.Company + " · Reçu de retrait"))));
        page.Blocks.Add(new Paragraph(new Run($"Colis {receipt.Reference}\nDestination : {receipt.Destination}\n" +
            $"Destinataire : {receipt.Recipient}\nRemis le {receipt.HandedAt.ToUniversalTime():dd/MM/yyyy HH:mm} UTC\n" +
            $"Port : {receipt.Collected-receipt.Storage:N0} FCFA · Magasinage : {receipt.Storage:N0} FCFA\nEncaissé au retrait : {receipt.Collected:N0} FCFA")));
        dialog.PrintDocument(((IDocumentPaginatorSource)page).DocumentPaginator, $"Retrait {receipt.Reference}");
    });

    private async void HandOverParcel(object sender,RoutedEventArgs e)=>await Run(async ()=>{
        if(!ParcelReference(out var id)) return;
        if(TransitStop.SelectedItem is not FreightStop point){TransitStatus.Text="Sélectionner la destination.";return;}
        var state=await InspectParcel(id);
        if(state?.State!="En attente de retrait") return;
        await RefreshShift();
        if(shift is null){TransitStatus.Text="Ouvrir une caisse.";return;}
        if(MessageBox.Show($"La pièce présentée correspond-elle à {state.Recipient} ? Confirmer {state.Due:N0} FCFA reçus, dont {state.Storage:N0} FCFA de magasinage, et attendre la validation avant de remettre le colis.",
            "Retrait en agence",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        TransitStatus.Text="Confirmation en cours. En cas de coupure, consulter l’état avant de reprendre les espèces.";
        using var reply=await api.PostAsJsonAsync($"api/fret/dossiers/{id}/retrait",new {point.TripId,point.Stop,
            session=shift,code=PickupCode.Password.Trim(),idSuffix=PickupDocument.Text.Trim(),amount=state.Due});
        if(!reply.IsSuccessStatusCode){TransitStatus.Text=await ErrorText(reply);return;}
        PickupCode.Clear();
        PickupDocument.Clear();
        await InspectParcel(id);
        await RefreshDestination();
    });
}
