using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sma5h.Helpers;
using Sma5h.Interfaces;
using Sma5h.Mods.Music.Helpers;
using Sma5h.Mods.Music.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Sma5h.Mods.Music.Services
{
    public class Nus3AudioService : INus3AudioService
    {
        private const int PinchBankOffset = 21;
        private const int MainMenuBankOffset = 31;
        private const int GeneratedBankIdCount = 41;

        private readonly ILogger _logger;
        private readonly IProcessService _processService;
        private readonly IAudioMetadataService _audioMetadataService;
        private readonly IAudioStateService _audioStateService;
        private readonly IOptionsMonitor<Sma5hMusicOptions> _config;
        private readonly string _nus3AudioExeFile;
        private readonly string _nus3BankTemplateFile;
        private readonly ushort _firstGeneratedBankId;
        private readonly HashSet<string> _pinchTones = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _mainMenuTones = new(StringComparer.OrdinalIgnoreCase);
        private int _nextRegularBank;
        private int _nextPinchBank;
        private int _nextMainMenuBank;

        public Nus3AudioService(IOptionsMonitor<Sma5hMusicOptions> config, IAudioMetadataService audioMetadataService,
            IAudioStateService audioStateService, IProcessService processService, ILogger<INus3AudioService> logger)
        {
            _logger = logger;
            _processService = processService;
            _audioMetadataService = audioMetadataService;
            _audioStateService = audioStateService;
            _config = config;
            _nus3AudioExeFile = ToolPathResolver.Resolve(
                config.CurrentValue.ToolsPath,
                MusicConstants.Resources.NUS3AUDIO_EXE_FILE,
                "Nus3Audio/nus3audio");
            _nus3BankTemplateFile = Path.Combine(config.CurrentValue.ResourcesPath, MusicConstants.Resources.NUS3BANK_TEMPLATE_FILE);

            var nus3BankIds = GetCoreNus3BankIds();
            _firstGeneratedBankId = (ushort)(nus3BankIds.Count > 0 ? nus3BankIds.Values.Max() + 1 : 1);
        }

        public bool GenerateNus3Audio(string toneId, string inputMediaFile, string outputMediaFile)
        {
            _logger.LogDebug("Generate nus3audio {InternalToneName} from {AudioInputFile} to {Nus3AudioOutputFile}", toneId, inputMediaFile, outputMediaFile);

            EnsureRequiredFilesAreFound();

            if (!File.Exists(inputMediaFile))
            {
                _logger.LogError("File {mediaPath} does not exist....", inputMediaFile);
                return false;
            }

            //Test nus3audio
            if (Path.GetExtension(inputMediaFile).ToLower() == ".nus3audio")
            {
                //Double checking that tone ids match
                var fileToneId = GetToneIdFromNus3Audio(inputMediaFile);
                //TODO : This doesn't seem to matter, but should definitely fix
                //if (fileToneId != toneId)
                //{
                //    _logger.LogError("The ToneId within the nus3audio {ToneIdNus3Audio} doesn't match the ToneId {ToneId} registered in the mod..", fileToneId, toneId);
                //    return false;
                //}
                File.Copy(inputMediaFile, outputMediaFile);
                return true;
            }

            //Handle conversation if necessary
            if (MusicConstants.EXTENSIONS_NEED_CONVERSION.Contains(Path.GetExtension(inputMediaFile).ToLower()))
                return ConvertIncompatibleFormat(toneId, ref inputMediaFile, outputMediaFile);

            //Create nus3audio
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outputMediaFile));
                _processService.RunProcess(_nus3AudioExeFile, $"-n -w \"{outputMediaFile}\"");
                _processService.RunProcess(_nus3AudioExeFile, $"-A {toneId} \"{inputMediaFile}\" -w \"{outputMediaFile}\"");
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error while generating nus3audio file");
                return false;
            }

            return true;
        }

        public string GetToneIdFromNus3Audio(string inputMediaFile)
        {
            _logger.LogDebug("Retrieving ToneId from {InputMediaFile}...", inputMediaFile);

            try
            {
                using (var memoryStream = new MemoryStream())
                {
                    using (var fileStream = File.Open(inputMediaFile, FileMode.Open, FileAccess.Read))
                    {
                        using (var w = new BinaryReader(fileStream))
                        {
                            w.BaseStream.Position = 0x48; //ToneId

                            var sb = new StringBuilder();
                            char c;
                            while ((c = w.ReadChar()) != '\0')
                            {

                                sb.Append(c);
                            };
                            return sb.ToString();
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e.Message);
                return null;
            }
        }

        public bool GenerateNus3Bank(string toneId, float volume, string outputMediaFile)
        {
            _logger.LogDebug("Generate nus3bank {InternalToneName} with volume {Volume} from {Nus3BankInputFile} to {Nus3BankOutputFile}", toneId, volume, _nus3BankTemplateFile, outputMediaFile);

            EnsureRequiredFilesAreFound();


            using (var memoryStreamWrite = new MemoryStream())
            {
                long nameIdPosition = 0;
                using (var memoryStreamRead = new MemoryStream())
                {
                    using (var fileStream = File.Open(_nus3BankTemplateFile, FileMode.Open, FileAccess.Read))
                    {
                        fileStream.CopyTo(memoryStreamWrite);
                        fileStream.Position = 0;
                        fileStream.CopyTo(memoryStreamRead);
                    }

                    //Automatically retrieve position nameId
                    using (var w = new BinaryReader(memoryStreamRead))
                    {
                        w.BaseStream.Position = 0x98;
                        var sizeBlock = w.ReadUInt16();
                        nameIdPosition = w.BaseStream.Position + sizeBlock - 2;
                    }
                }

                var bytes = memoryStreamWrite.ToArray();
                var found = ByteHelper.Locate(bytes, new byte[] { 0xE8, 0x22, 0x00, 0x00 });

                using (var w = new BinaryWriter(memoryStreamWrite))
                {
                    w.BaseStream.Position = nameIdPosition; //NameId
                    w.Write(GetNewNus3BankId(toneId));
                    if (found.Length != 3)
                    {
                        _logger.LogError("Error while locating the volume offset in the nus3bank");
                    }
                    else
                    {
                        w.BaseStream.Position = found[1] + 4;
                        w.Write(volume);
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(outputMediaFile));
                var outputBytes = memoryStreamWrite.ToArray();
                File.WriteAllBytes(outputMediaFile, outputBytes);

                if (found.Length == 3)
                    _logger.LogDebug("Wrote nus3bank {InternalToneName} volume {Volume} at offset {VolumeOffset}", toneId, BitConverter.ToSingle(outputBytes, found[1] + 4), found[1] + 4);
            }

            return true;
        }

        public void ResetGeneratedNus3BankIds()
        {
            _nextRegularBank = 0;
            _nextPinchBank = 0;
            _nextMainMenuBank = 0;
            _pinchTones.Clear();
            _mainMenuTones.Clear();

            //map streamids and infoids to the toneid s
            var tonesByStreamId = _audioStateService.GetBgmStreamPropertyEntries()
                .ToDictionary(stream => stream.StreamId, stream => stream.DataName0);
            var tonesByInfoId = _audioStateService.GetBgmAssignedInfoEntries()
                .ToDictionary(info => info.InfoId, info => tonesByStreamId.GetValueOrDefault(info.StreamId ?? string.Empty));

            var streamSets = _audioStateService.GetBgmStreamSetEntries().ToDictionary(set => set.StreamSetId);

            //create set of pinch tones
            foreach (var streamSet in streamSets.Values)
            {
                if (!string.Equals(streamSet.SpecialCategory, "sf_situationlink", StringComparison.OrdinalIgnoreCase))
                    continue;

                var pinchTone = tonesByInfoId.GetValueOrDefault(streamSet.Info1 ?? string.Empty);
                if (!string.IsNullOrEmpty(pinchTone))
                    _pinchTones.Add(pinchTone);
            }

            //create set of main menu songs
            var mainMenu = _audioStateService.GetPlaylists()
                .FirstOrDefault(playlist => string.Equals(playlist.Id, "bgmsmashmenu", StringComparison.OrdinalIgnoreCase));
            if (mainMenu == null)
                return;

            var bgmById = _audioStateService.GetBgmDbRootEntries().ToDictionary(bgm => bgm.UiBgmId);
            foreach (var track in mainMenu.Tracks)
            {
                var bgm = bgmById.GetValueOrDefault(track.UiBgmId ?? string.Empty);
                var streamSet = streamSets.GetValueOrDefault(bgm?.StreamSetId ?? string.Empty);
                var tone = tonesByInfoId.GetValueOrDefault(streamSet?.Info0 ?? string.Empty);
                if (!string.IsNullOrEmpty(tone))
                    _mainMenuTones.Add(tone);
            }
        }

        private ushort GetNewNus3BankId(string toneId)
        {  
            //main menu range 31-40
            if (_mainMenuTones.Contains(toneId))
            {
                var bankId = (ushort)(_firstGeneratedBankId + MainMenuBankOffset + _nextMainMenuBank);
                _nextMainMenuBank = (_nextMainMenuBank + 1) % (GeneratedBankIdCount - MainMenuBankOffset);
                return bankId;
            }

            //pinch main range 21-30
            if (_pinchTones.Contains(toneId))
            {
                var bankId = (ushort)(_firstGeneratedBankId + PinchBankOffset + _nextPinchBank);
                _nextPinchBank = (_nextPinchBank + 1) % (MainMenuBankOffset - PinchBankOffset);
                return bankId;
            }
            
            //regular main range 0-20
            var regularBankId = (ushort)(_firstGeneratedBankId + _nextRegularBank);
            _nextRegularBank = (_nextRegularBank + 1) % PinchBankOffset;
            return regularBankId;
        }

        private void EnsureRequiredFilesAreFound()
        {
            if (!File.Exists(_nus3AudioExeFile))
                throw new Exception($"nus3audio.exe: {_nus3AudioExeFile} could not be found.");

            if (!File.Exists(_nus3BankTemplateFile))
                throw new Exception($"template.nus3bank: {_nus3BankTemplateFile} could not be found.");
        }

        private bool ConvertIncompatibleFormat(string toneId, ref string inputMediaFile, string outputMediaFile, bool isFallback = false)
        {
            bool result = false;
            var formatConversation = isFallback ? _config.CurrentValue.Sma5hMusic.AudioConversionFormatFallBack : _config.CurrentValue.Sma5hMusic.AudioConversionFormat;
            var tempFile = Path.Combine(_config.CurrentValue.TempPath, string.Format(MusicConstants.Resources.NUS3AUDIO_TEMP_FILE, formatConversation));
            if (_audioMetadataService.ConvertAudio(inputMediaFile, tempFile))
            {
                inputMediaFile = tempFile;
                result = GenerateNus3Audio(toneId, inputMediaFile, outputMediaFile);
            }
            if (File.Exists(tempFile))
                File.Delete(tempFile);

            if (!result && !isFallback && !string.IsNullOrEmpty(_config.CurrentValue.Sma5hMusic.AudioConversionFormatFallBack)
                && _config.CurrentValue.Sma5hMusic.AudioConversionFormat.ToLower() != _config.CurrentValue.Sma5hMusic.AudioConversionFormatFallBack.ToLower())
            {
                _logger.LogWarning("The conversion from {InputMediaFile} to {OutputMediaFile} failed. Trying fallback conversation format.", inputMediaFile, outputMediaFile);
                return ConvertIncompatibleFormat(toneId, ref inputMediaFile, outputMediaFile, true);
            }

            return result;
        }

        private Dictionary<string, ushort> GetCoreNus3BankIds()
        {
            var output = new Dictionary<string, ushort>();

            var nusBankResourceFile = Path.Combine(_config.CurrentValue.ResourcesPath, MusicConstants.Resources.NUS3BANK_IDS_FILE);
            if (!File.Exists(nusBankResourceFile))
                return output;

            _logger.LogDebug("Retrieving NusBankIds from CSV {CSVResource}", nusBankResourceFile);
            using (var reader = new StreamReader(nusBankResourceFile))
            {
                var csvConfiguration = new CsvConfiguration(CultureInfo.InvariantCulture)
                {
                    PrepareHeaderForMatch = (args) => Regex.Replace(args.Header, @"\s", string.Empty)
                };
                using (var csv = new CsvReader(reader, csvConfiguration))
                {
                    var records = csv.GetRecords<dynamic>();
                    foreach (var record in records)
                    {
                        var id = Convert.ToUInt16(record.ID, 16);
                        output.Add(record.NUS3BankName, id);
                    }
                }
            }
            return output;
        }
    }
}
