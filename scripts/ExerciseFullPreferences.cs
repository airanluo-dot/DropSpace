using System.Runtime.InteropServices;
using DropSpace.App.Services.Media;
using DropSpace.App.ViewModels;
using DropSpace.App.Views;
using DropSpace.App.Views.Music;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Services.Diagnostics;
internal static partial class AgentIntegrationCheck
{
    [DllImport("user32.dll")]private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]private static extern void keybd_event(byte code, byte scan, uint flags, nuint extra);

    private static async Task WalkNativePreferences(ServiceProvider services, MainPage page, Window window, Action<bool,string> check)
    {
        var vm=services.GetRequiredService<MainViewModel>();
        var original=vm.Settings;
        var store=services.GetRequiredService<ISettingsService>();
        var service=services.GetRequiredService<AiLyricsService>();
        static string Id(FrameworkElement e)=>AutomationProperties.GetAutomationId(e);
        static void Click(Button button){
            var peer=FrameworkElementAutomationPeer.CreatePeerForElement(button)??new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
        }
        var handle=WinRT.Interop.WindowNative.GetWindowHandle(window);
        void Press(byte key){
            if(GetForegroundWindow()!=handle)throw new InvalidOperationException("Keyboard focus left the private fixture");
            keybd_event(key,0,0,0);
            keybd_event(key,0,2,0);
        }
        async Task Wait(Func<bool> f,string clause){
            for(var i=0;i<180;i++){
                if(f())return;
                await Task.Delay(30);
            }
            var observed=Overlay().OfType<Button>().Where(b=>b.IsLoaded).Select(b=>b.Name).Where(n=>n.Length>0).Take(12);
            throw new TimeoutException(clause+" "+vm.CurrentSection+" "+vm.Settings.Lyrics.TranslationSource+" "+string.Join(",",observed));
        }
        IEnumerable<FrameworkElement> Overlay()=>VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
            .Where(p=>p.IsOpen && p.Child is not null).SelectMany(p=>Elements(p.Child));
        T Control<T>(string id)where T:FrameworkElement=>Elements(page).OfType<T>().Single(e=>Id(e)==id);
        T Field<T>(string id)where T:FrameworkElement=>Overlay().OfType<T>().Single(e=>Id(e)==id);
        async Task Confirm(bool accept=true){
            var name=accept?"PrimaryButton":"CloseButton";
            Button? Button()=>Overlay().OfType<Button>().FirstOrDefault(b=>b.Name==name&&b.IsEnabled&&b.IsLoaded);
            await Wait(()=>Button()!=null,"Dialog "+name);
            await Task.Delay(240);
            Click(Button()!);
            await Wait(()=>Button() is null,"Dismiss "+name);
            await Task.Delay(220);
        }
        async Task Search(string query){
            await page.OpenSettingsPageAsync("General");
            var find=(AutoSuggestBox)page.FindName("SettingsFind");
            await Wait(()=>find.IsLoaded&&find.ActualWidth>0,"Settings search loaded");
            window.Activate();
            SetForegroundWindow(handle);
            await Task.Delay(180);
            var input=Elements(find).OfType<TextBox>().First();
            input.Focus(FocusState.Keyboard);
            await Task.Delay(75);
            foreach(var letter in query){ Press((byte)letter);await Task.Delay(75); }
            await Wait(()=>find.ItemsSource is MainPage.SettingHit[] hits&&hits.Length>0&&hits[0].Key=="Music","Settings suggestions");
            Press(13);
            await Wait(()=>vm.IsMusicVisible && Elements(page).OfType<AiLyricsSettingsCard>().Any(card=>card.Options.IsExpanded),"Results open the focused group");
            await Task.Delay(500);
            var choice=Control<ComboBox>("TranslationSource");
            check(choice.IsLoaded&&choice.ActualHeight>1&&choice.FocusState!=FocusState.Unfocused,query+" focuses the visible translation source");
        }
        async Task Switch(int source,bool accept=true){
            var choice=Control<ComboBox>("TranslationSource");
            await Wait(()=>choice.IsEnabled,"Source ready");
            var previous=(int)vm.Settings.Lyrics.TranslationSource;
            choice.SelectedIndex=source;
            if(source!=0)await Confirm(accept);
            var wanted=accept?source:previous;
            await Wait(()=>choice.IsEnabled&&choice.SelectedIndex==wanted&&(int)vm.Settings.Lyrics.TranslationSource==wanted,"Persist source");
            check((int)(await store.LoadAsync()).Lyrics.TranslationSource==wanted,"Persisted source "+wanted+" consent "+accept);
            bool Presented(string id)
            {
                DependencyObject? target=Elements(page).SingleOrDefault(e=>Id(e)==id);
                if(target is not FrameworkElement {IsLoaded:true})return false;
                for(;target is not null;target=VisualTreeHelper.GetParent(target))
                    if(target is UIElement {Visibility:Visibility.Collapsed})return false;
                return true;
            }
            check(Presented("AiLyricsGpuBackend")== (wanted==0) && Presented("TranslationAdd")== (wanted!=0), "Provider panel follows source "+wanted);
        }
        async Task<Guid> Edit(string name,bool edit=false,bool unchanged=false){
            var button=Control<Button>(edit?"TranslationEdit":"TranslationAdd");
            await Wait(()=>button.IsEnabled,"Profile editing ready");
            Click(button);
            await Wait(()=>Overlay().Any(e=>Id(e)=="TranslationProfileName"),"Show editor");
            var old=vm.Settings.Lyrics.ActiveTranslationProfile;
            if(!unchanged){
                Field<TextBox>("TranslationProfileName").Text=name;
                var cloud=vm.Settings.Lyrics.TranslationSource==LyricsTranslationSource.CloudApi;
                Field<TextBox>("TranslationAddress").Text=cloud?"https://example.invalid/v1":"http://localhost:1234/v1";
                Field<ComboBox>("TranslationModelId").Text="demo-"+name;
                if(cloud)Field<PasswordBox>("TranslationApiKey").Password=Guid.NewGuid().ToString("N");
            }
            await Confirm();
            await Wait(()=>Control<Button>("TranslationEdit").IsEnabled && vm.Settings.Lyrics.ActiveTranslationProfile!=Guid.Empty,"Saved active profile");
            var selected=vm.Settings.Lyrics;
            var active=selected.ActiveTranslationProfile;
            var saved=await service.Profiles.OpenAsync(active,selected.TranslationSource,default);
            check(saved.Connection.Name==name && saved.Connection.Model=="demo-"+name && saved.HasKey==(selected.TranslationSource==LyricsTranslationSource.CloudApi),
              "Native edit and Windows store agree for "+name);
            check((unchanged && old==active)||(!unchanged && old!=active),"Only changed drafts replace profile identity");
            return active;
        }
        async Task Remove(){
            var button=Control<Button>("TranslationDelete");
            await Wait(()=>button.IsEnabled,"Remove enabled");
            Click(button);
            await Confirm();
            await Wait(()=>vm.Settings.Lyrics.ActiveTranslationProfile==Guid.Empty && !button.IsEnabled,"Remove selection");
        }
        try{
            check(!original.Lyrics.AiTranslationEnabled,"Use only the inactive offline default");
            await Search("API");
            await Switch(2,false);
            await Switch(1);
            var card=Elements(page).OfType<AiLyricsSettingsCard>().First();
            check(card.ProfileControl==Control<Button>("TranslationAdd"), "No empty profile selector before the first save");
            var first=await Edit("A");
            check(card.ProfileControl==Control<ComboBox>("TranslationProfile"), "Actual saved profiles expose a chooser");
            var second=await Edit("B");
            await Edit("B",true,true);
            var selector=Control<ComboBox>("TranslationProfile");
            await Wait(()=>selector.Items.Count==2&&selector.IsEnabled,"Two local profiles");
            selector.SelectedIndex=0;
            await Wait(()=>vm.Settings.Lyrics.ActiveTranslationProfile==first && selector.IsEnabled,"Return to local A");
            check(first!=second &&(await store.LoadAsync()).Lyrics.LocalTranslationProfile==first, "Durable A to B to A selection");
            await Switch(2);
            var cloud=await Edit("Cloud");
            await Search("GPU");
            check(vm.Settings.Lyrics.ActiveTranslationProfile==cloud, "Hidden GPU search leaves cloud configuration untouched");
            await Switch(0);
            await Switch(1);
            check(vm.Settings.Lyrics.ActiveTranslationProfile==first,"Local profile restored after round trip");
            await Remove();
            await Wait(()=>selector.Items.Count==1&&selector.IsEnabled,"Leave independent profile selectable");
            selector.SelectedIndex=0;
            await Wait(()=>vm.Settings.Lyrics.ActiveTranslationProfile==second && selector.IsEnabled,"Choose remaining profile");
            await Remove();
            await Switch(2);
            check(vm.Settings.Lyrics.ActiveTranslationProfile==cloud,"Separate cloud profile retained");
            await Remove();
            check(card.ProfileControl==Control<Button>("TranslationAdd"), "Last profile removal restores the single add action");
            await Switch(0);
            check((await service.Profiles.ListAsync(LyricsTranslationSource.LocalService,default)).Count==0 &&
                (await service.Profiles.ListAsync(LyricsTranslationSource.CloudApi,default)).Count==0,
                "No profiles left after native delete");
        }finally{
            foreach(var source in new[]{LyricsTranslationSource.LocalService,LyricsTranslationSource.CloudApi})
                foreach(var profile in await service.Profiles.ListAsync(source,default))
                    await service.Profiles.DeleteAsync(profile.Connection.Id,default);
            await vm.UpdateSettingsAsync(original);
            await vm.NavigateAsync("Space");
        }
    }
}
