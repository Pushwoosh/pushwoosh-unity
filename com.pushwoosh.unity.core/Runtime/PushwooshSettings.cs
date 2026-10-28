using UnityEngine;

public class PushwooshSettings : ScriptableObject
{
    private const string ResourcePath = "PushwooshSettings";

    [SerializeField] private string _applicationCode = "";

    // Read by the iOS build postprocessor, set in Window > Pushwoosh SDK Setup
    [SerializeField] private bool _iosUseCocoaPods;
    [SerializeField] private string[] _iosModules = new string[0];

    public string ApplicationCode => _applicationCode;

    private static PushwooshSettings _instance;

    public static PushwooshSettings Instance
    {
        get
        {
            if (_instance == null)
                _instance = Resources.Load<PushwooshSettings>(ResourcePath);
            return _instance;
        }
    }
}
