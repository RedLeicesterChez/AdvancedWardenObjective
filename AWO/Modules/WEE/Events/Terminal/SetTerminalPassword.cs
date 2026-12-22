using AWO.Modules.TSL;
using Dissonance;
using GameData;
using GTFO.API;
using LevelGeneration;
using Localization;
using SNetwork;

namespace AWO.Modules.WEE.Events;

internal sealed class SetTerminalPassword : BaseEvent
{
    public override WEE_Type EventType => WEE_Type.SetTerminalPassword;
    public override bool AllowArrayableGlobalIndex => true;
    
    public static readonly Dictionary<(uint, string), Queue<WardenObjectiveEventData>> LogEventQueue = new();
    
    protected override void OnSetup()
    {
        LevelAPI.OnLevelCleanup += LogEventQueue.Clear;
    }

    protected override void TriggerCommon(WEE_EventData e)
    {
        foreach (var ePassword in e.SetTerminalPassword.Values)
        {
            if (!TryGetTerminalFromZone(e, ePassword.TerminalIndex, out var term)) 
                continue;

            switch (ePassword.Type)
            {
                case WEE_SetTerminalPassword.PasswordEventType.Add:
                    var password = ePassword.Password;
                    
                    if (ePassword.Password.Length < 1)
                    {
                        //Untested if it syncs with clients but should be fine (I hope)
                        uint seed = EntryPoint.SessionRand.Next();
                        if (ePassword.MakePasswordComplex)
                        {
                            password = SerialGenerator.GenerateComplexPassword(seed, ePassword.PasswordLength);
                        }
                        else
                        {
                            password = SerialGeneratorManager.GetCodeWord((SerialGeneratorManager.CodeWordLength)ePassword.PasswordLength);
                        }
                        //Logger.Debug($"Generated random password: {password}");
                    }
                    
                    if (password.Length > 25)
                    {
                        LogWarning($"Password {password} exceeds 25 character limit, trimming to fit!");
                        password = password[..25];
                    }
                    else if (password.Length == 0)
                    {
                        LogError($"Password is empty, cannot add to terminal!");
                        return;
                    }

                    List<string> passwordParts = new();

                    if (ePassword.PasswordLocations.Values.Count == 0)
                    {
                        goto abcde; //I'm lazy lol but basically this makes it so we can password lock a term without a log
                    }

                    //Password splitting bullshit
                    if (password.Length % ePassword.PasswordLocations.Values.Count == 0)
                    {
                        //I am not good at keeping track of all of this bullshit
                        char[] activeSplitPassword = new string('-', password.Length).ToCharArray();
                         
                        int splitPartLength = password.Length / ePassword.PasswordLocations.Values.Count;

                        //Remind me to never touch for loops again I fucking hate this
                        for (int i = 0; i < password.Length; i += splitPartLength)
                        {
                            string passwordPart = password.Substring(i, splitPartLength);
                            //Logger.Debug($"Separating password into parts current part: {passwordPart}");
                            
                            for (int i2 = 0; i2 < passwordPart.Length; i2++)
                            {
                                activeSplitPassword[i + i2] = passwordPart[i2];
                            }
                            
                            //Each password part has the - bits
                            passwordParts.Add(new string(activeSplitPassword));
                            activeSplitPassword = new string('-', password.Length).ToCharArray();
                        }

                        foreach (string passwordPart in passwordParts)
                        {
                            Logger.Debug($"Got password part: {passwordPart}");
                        }
                    }
                    else
                    {
                        Logger.Error($"Password was not divisible as such only one password will be created");
                        passwordParts.Add(password);
                    }
                    
                    abcde:

                    for (int i = 0; i < passwordParts.Count; ++i)
                    {
                        var passwordLocations = ePassword.PasswordLocations[i];
                        
                        //Untested if this is accurate for clients (it's copied from EOS so it should be fine)
                        int locationIndex = Builder.SessionSeedRandom.Range(0, passwordLocations.Count);
                        var passwordLocationData = passwordLocations[locationIndex];

                        //Will maybe be asked to condense these if statements further but I'm not really sure how to
                        if (!Builder.CurrentFloor.TryGetZoneByLocalIndex(passwordLocationData.Dimension,
                                passwordLocationData.Layer, passwordLocationData.LocalIndex, out LG_Zone zone))
                        {
                            LogError($"Failed to get the zone for the terminal password log \nLocationData: Dimension: {passwordLocationData.Dimension} Layer: {passwordLocationData.Layer} Zone: {passwordLocationData.LocalIndex}");
                            continue;
                        }

                        if (!zone.TerminalsSpawnedInZone[passwordLocationData.TerminalIndex])
                        {
                            LogError($"Failed to get the specified Terminal from the following zone \nLocationData: Dimension: {passwordLocationData.Dimension} Layer: {passwordLocationData.Layer} Zone: {passwordLocationData.LocalIndex} TerminalIndex: {passwordLocationData.TerminalIndex}");
                            continue;
                        }

                        LG_ComputerTerminal logTerm = zone.TerminalsSpawnedInZone[passwordLocationData.TerminalIndex];
                        
                        TerminalLogFileData passwordLog = new()
                        {
                            FileName = $"key{i + 1}_{LG_TerminalPasswordLinkerJob.GetTerminalNumber(term)}{(passwordParts.Count > 1 ? $"_{i}" : "")}.LOG".ToUpper(),
                            FileContent = new LocalizedText() { UntranslatedText = string.Format(Text.Get(passwordParts.Count > 1 ? 1431221909 : 2260297836), passwordParts[i]), Id = 0u }
                        };
                        
                        var events = ResolveFieldsFallback(e.Events, passwordLocationData.EventsOnPasswordRead);
                        
                        if (events.Any())
                        {
                            LogEventQueue[(logTerm.SyncID, passwordLog.FileName)] = new(events);
                        }
                        
                        //LogDebug($"Adding password: {passwordLog.FileContent} to terminal: {logTerm.PublicName}");
                        logTerm.AddLocalLog(passwordLog);
                    }

                    // If already locked, only the answer needs to be changed
                    if (term.IsPasswordProtected)
                    {
                        term.m_password = password;
                        LogDebug($"Updated terminal {ePassword.TerminalIndex} in {e.DimensionIndex}, {e.Layer}, {e.LocalIndex} to password {password}");
                        return;
                    }

                    term.LockWithPassword(password, ePassword.PasswordHintText);
                    // If term has been unlocked previously, input is no longer allowed
                    if (term.CurrentStateName != TERM_State.EnterPassword)
                        term.GetState((int)TERM_State.EnterPassword).Cast<LG_TERM_EnterPassword>().EnableInput();

                    if (SNet.IsMaster)
                    {
                        switch (term.CurrentStateName)
                        {
                            case TERM_State.Sleeping:
                            case TERM_State.Awake:
                            case TERM_State.PasswordProtected:
                            case TERM_State.EnterPassword:
                                break;
                            // I sure hope nothing goes wrong with this
                            default:
                                var interactionSource = term.m_localInteractionSource ?? term.m_syncedInteractionSource;
                                if (interactionSource != null)
                                    term.ChangeState(TERM_State.EnterPassword);
                                else
                                    term.ChangeState(TERM_State.PasswordProtected);
                                break;
                        }
                    }
                    LogDebug($"Updated terminal {ePassword.TerminalIndex} in {e.DimensionIndex}, {e.Layer}, {e.LocalIndex} to password {password}");
                    break;

                case WEE_SetTerminalPassword.PasswordEventType.Remove:
                    if (!term.IsPasswordProtected)
                        return;

                    term.IsPasswordProtected = false;
                    var cmd = term.m_command;
                    cmd.AddOutput("");
                    cmd.AddOutput(TerminalLineType.Normal, "<color=green>Security protocol deactivated.</color>");
                    cmd.AddOutput(TerminalLineType.Normal, "<color=green>Terminal unlocked.</color>");
                    cmd.AddOutput("");
                    if (SNet.IsMaster)
                    {
                        switch (term.CurrentStateName)
                        {
                            case TERM_State.PasswordProtected:
                                term.ChangeState(TERM_State.Awake);
                                break;
                            case TERM_State.EnterPassword:
                                term.ChangeState(TERM_State.PlayerInteracting);
                                break;
                        }
                    }
                    LogDebug($"Removed password from terminal {ePassword.TerminalIndex} in {e.DimensionIndex}, {e.Layer}, {e.LocalIndex}");
                    break;
            }
        }
    }
}