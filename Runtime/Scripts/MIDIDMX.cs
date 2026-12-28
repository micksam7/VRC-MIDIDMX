using UdonSharp;
using UnityEngine;
using VRC.SDK3.Midi;
using VRC.SDKBase;
using VRC.Udon;
using System;
using UnityEngine.UI;


#if !COMPILER_UDONSHARP && UNITY_EDITOR
using UnityEditor.Build;
using UnityEditor;
using UdonSharpEditor;
#endif

//micca code
//midi event handling is written to keep the number of non-extern ops low
//so most of the work is shuffled off to a shader

public enum MIDIDMXMode : int
{
    VRSL,
    VRSLNineUniverse,
    MDMX,
    MDMXOld,
    VRSLVertical,
    MDMX2
};

//Attempts to execute after video players [to replace DMX texture]
//If this doesn't work, you may need to come up with your own solution [definitely ping me about it though!]
//See funny reflection used for the vrsl readback
[DefaultExecutionOrder(1)]
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class MIDIDMX : UdonSharpBehaviour
{
    [Header("DMX Configuration")]
    public MIDIDMXMode mode = 0;
    public RenderTexture DMXTexture;
    public Material MIDIDMXRenderMat;

    [Tooltip("Fixes MIDIDMX in some VRSL capture setups.")]
    public bool vrslCameraFix = false;
    public UdonSharpBehaviour vrslReadback;
    [NonSerialized] public RenderTexture readbackStoredTexture;
    [NonSerialized] public RenderTexture internalTexture;

    //for later use
    [HideInInspector] public uint configVersion = 2;

    [Header("Data Masking [Advanced]")]
    public bool enableMask = false;
    public Material conversionMat;
    public uint maskIndex = 0;
    public Texture[] masks;

    [Header("Status Logo")]
    public Image logoButton;

    private int dataBlock = 0;

    private float lastUpdate = 0;

    bool state = false;
    bool previousState = false;
    int knockState = 0;

    //lockout stuff
    bool lockOut = false;
    bool logoBlink = false;
    float lockOutDisplayTimer = 0f;

    Component[] eventObjects = new Component[0];
    string[] eventCallbacks = new string[0];

    //float for final shader
    [NonSerialized]
    private Vector4[][] data = {
        new Vector4[2048], new Vector4[2048], new Vector4[2048], new Vector4[2048],
        new Vector4[2048], new Vector4[2048], new Vector4[2048], new Vector4[2048], };

    void Start()
    {
        if (vrslReadback != null) {
            readbackStoredTexture = (RenderTexture) vrslReadback.GetProgramVariable("texture");
        }

        internalTexture = new RenderTexture(DMXTexture);
        internalTexture.name = "MIDIDMX Temporary Texture"; //only for editor really

        MIDIDMXRenderMat.SetInt("_Mode", (int)mode);
        //disable all the keywords then enable the correct one
        MIDIDMXRenderMat.DisableKeyword("_MODE_VRSL");
        MIDIDMXRenderMat.DisableKeyword("_MODE_VRSL9");
        MIDIDMXRenderMat.DisableKeyword("_MODE_MDMX");
        MIDIDMXRenderMat.DisableKeyword("_MODE_MDMX0");
        MIDIDMXRenderMat.DisableKeyword("_MODE_VRSLV");
        MIDIDMXRenderMat.DisableKeyword("_MODE_MDMX2");

        switch (mode)
        {
            case MIDIDMXMode.VRSL:
                MIDIDMXRenderMat.EnableKeyword("_MODE_VRSL");
                break;
            case MIDIDMXMode.VRSLNineUniverse:
                MIDIDMXRenderMat.EnableKeyword("_MODE_VRSL9");
                break;
            case MIDIDMXMode.MDMX:
                MIDIDMXRenderMat.EnableKeyword("_MODE_MDMX");
                break;
            case MIDIDMXMode.MDMXOld:
                MIDIDMXRenderMat.EnableKeyword("_MODE_MDMX0");
                break;
            case MIDIDMXMode.VRSLVertical:
                MIDIDMXRenderMat.EnableKeyword("_MODE_VRSLV");
                break;
            case MIDIDMXMode.MDMX2:
                MIDIDMXRenderMat.EnableKeyword("_MODE_MDMX2");
                break;
        }

        if (logoButton != null)
        {
            logoButton.color = Color.white;
        }

        state = false;
    }

    #region Public Methods

    /// <summary>
    /// Gets current state of MIDIDMX.
    /// True if MIDIDMX is active.
    /// False if MIDIDMX is inactive or lost the data stream.
    /// </summary>
    /// <returns></returns>
    public bool GetState()
    {
        return state;
    }

    /// <summary>
    /// Gets current lock out state.
    /// True if MIDIDMX is locked out and will not activate.
    /// False if MIDIDMX is not locked out and will activate and function.
    /// </summary>
    /// <returns></returns>
    public bool GetLockOutState()
    {
        return lockOut;
    }

    /// <summary>
    /// Register a callback when MIDIDMX's state changes.
    /// Use GetState() to check what state MIDIDMX is currently in.
    /// </summary>
    /// <param name="obj">UdonBehavior to call back to</param>
    /// <param name="callback">Function to call within that UdonBehavior</param>
    /// <returns></returns> 
    public void _RegisterEvent(Component obj, string callback)
    {
        eventObjects = Add(eventObjects, obj);
        eventCallbacks = Add(eventCallbacks, callback);
    }
    
    /// <summary>
    /// MIDIDMX is intended to be started externally by a compatible gridnode, but if you know what you're doing here you go
    /// This force-starts a MIDIDMX session. A gridnode must be connected or it will timeout after 5 seconds.
    /// </summary>
    /// <returns></returns> 
    public void ForceMidiStart()
    {
        Debug.Log("[MIDIDMX] Session started by external script.");
        MidiStart();
    }

    /// <summary>
    /// Force stops a MIDIDMX session. An external gridnode can still re-create the session.
    /// </summary>
    /// <returns></returns> 
    public void ForceMidiEnd()
    {
        Debug.Log("[MIDIDMX] Session ended by external script.");
        MidiEnd();
    }

    /// <summary>
    /// Locks out MIDIDMX so it cannot be used or called.
    /// </summary>
    /// <param name="lockOutState">true = MIDIDMX is locked out and will not function; false = MIDIDMX is available and will function as normal</param>
    /// <returns></returns> 
    public void LockOut(bool lockOutState)
    {
        if (lockOutState != lockOut)
        {
            lockOut = lockOutState;

            if (lockOut) {
                logoButton.color = Color.red;
                lockOutDisplayTimer = 0f;
            } else {
                logoButton.color = Color.white;
            }
        }

        if (lockOut && state)
        {
            Debug.Log("[MIDIDMX] Session ended by lockout.");
            MidiEnd();
        }
    }

    //GUI call
    public void ToggleLockOut()
    {
        LockOut(!lockOut);
    }

    void ProcessEvents()
    {
        for (int i = 0; i < eventObjects.Length; i++)
        {
            if (!eventObjects[i]) continue;
            UdonBehaviour behaviour = (UdonBehaviour) eventObjects[i];
            if (Utilities.IsValid(behaviour))
                behaviour.SendCustomEvent(eventCallbacks[i]);
        }
    }

    #endregion

    #region Processing

    //midi packet: 4 bit + 7 bit + 7 bit - decode into: 10 bit address, 8 bit value
    //we do weird shit here to reduce the number of midi commands going into client
    //because of _fun_ buffer issues [see below in midicontrolchange]
    public override void MidiNoteOn(int channel, int number, int velocity)
    {
        int address = (channel << 6) + ((number >> 1) & 0xFF);
        velocity += (number << 7) & 0xFF;
        //Debug.Log($"MIDION: {address} = {velocity}");
        int dataBlockInterlaced = dataBlock % 8; 
        if (dataBlock < 8) {
            data[dataBlockInterlaced][address].x = velocity;
        } else if (dataBlock < 16) {
            data[dataBlockInterlaced][address].y = velocity;
        } else if (dataBlock < 24) {
            data[dataBlockInterlaced][address].z = velocity;
        } else if (dataBlock < 32) {
            data[dataBlockInterlaced][address].w = velocity;
        }
    }

    //other half of the block
    public override void MidiNoteOff(int channel, int number, int velocity)
    {
        int address = (channel << 6) + ((number >> 1) & 0xFF) + 1024;
        velocity += (number << 7) & 0xFF;
        //Debug.Log($"MIDIOFF: {address} = {velocity}");
        int dataBlockInterlaced = dataBlock % 8;
        if (dataBlock < 8) {
            data[dataBlockInterlaced][address].x = velocity;
        } else if (dataBlock < 16) {
            data[dataBlockInterlaced][address].y = velocity;
        } else if (dataBlock < 24) {
            data[dataBlockInterlaced][address].z = velocity;
        } else if (dataBlock < 32) {
            data[dataBlockInterlaced][address].w = velocity;
        }
    }

    public override void MidiControlChange(int channel, int number, int value)
    {
        //all control messages are channel 15 and note 127
        if (channel != 15 || number != 127) return;

        //knocking to start MIDIDMX
        if (!state)
        {
            if (knockState == 0 && value == 101)
            {
                knockState = 1;
            }
            else if (knockState == 1 && value == 120)
            {
                knockState = 2;
            }
            else if (knockState == 2 && value == 107)
            {
                if (!lockOut) {
                    Debug.Log("[MIDIDMX] Session started by knock code.");
                    MidiStart();
                } else {
                    Debug.Log("[MIDIDMX] Got knock code, but MIDIDMX is locked out, cannot enable.");
                    knockState = 0;
                    if (Time.fixedTime - lockOutDisplayTimer > 10f) {
                        lockOutDisplayTimer = Time.fixedTime;
                    }
                }
            }
            else
            {
                knockState = 0;
                return;
            }
        }

        //bank swapping for more than 2k of channels [requires 9 Universe VRSL or MDMX]
        if (value >= 0 && value < 32)
        {
            dataBlock = value;
            Debug.Log("MIDIBLOCK" + value.ToString());
        }

        //clear all channels
        if (value == 100)
        {
            ClearChannels();
        }

        //terminate session immediately
        if (value == 126)
        {
            Debug.Log("[MIDIDMX] Session ended by command code.");
            MidiEnd();
        }

        //Because of a _very_ fun bug in the portmidi C# adapter [that VRC uses], we need this to ensure we can keep sending data
        //So we spam the logs and the grid reads it to make sure vrc is ready for more, and the client is still alive
        //Otherwise, we can overflow the midi buffer and cause a very nasty client crash. :)
        if (value == 127)
        {
            lastUpdate = Time.fixedTime;
            Debug.Log("MIDIREADY");
        }
    }

    private void ClearChannels()
    {
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = new Vector4[2048];
        }
    }

    void Update()
    {
        //Only update if we're getting the ping packet
        //Otherwise we release the texture [assuming script order is right :)]
        if (state && lastUpdate > Time.fixedTime - 5)
        {
            //tho those ids should be ints tbh
            MIDIDMXRenderMat.SetVectorArray("_Block0", data[0]);
            MIDIDMXRenderMat.SetVectorArray("_Block1", data[1]);
            MIDIDMXRenderMat.SetVectorArray("_Block2", data[2]);
            MIDIDMXRenderMat.SetVectorArray("_Block3", data[3]);
            MIDIDMXRenderMat.SetVectorArray("_Block4", data[4]);
            MIDIDMXRenderMat.SetVectorArray("_Block5", data[5]);
            MIDIDMXRenderMat.SetVectorArray("_Block6", data[6]);
            MIDIDMXRenderMat.SetVectorArray("_Block7", data[7]);

            MIDIDMXRenderMat.SetFloat("_MaskingEnable", enableMask ? 1f : 0f);
            if (enableMask && maskIndex < masks.Length) {
                if (conversionMat != null)
                    VRCGraphics.Blit(null, DMXTexture, conversionMat);

                VRCGraphics.Blit(DMXTexture, internalTexture, MIDIDMXRenderMat); 
                MIDIDMXRenderMat.SetTexture("_MaskingTex", masks[maskIndex]);
            } else
            {
                VRCGraphics.Blit(null, internalTexture, MIDIDMXRenderMat); //generates the dmx gridnode
            }

            VRCGraphics.Blit(internalTexture, DMXTexture); //replaces the video texture
        }
        else if (state)
        {
            Debug.Log("[MIDIDMX] Session ended by timeout.");
            MidiEnd();
        }

        //Process registered events
        if (previousState != state)
        {
            previousState = state;
            ProcessEvents();
        }

        //make logo flash to indicate MIDIDMX is locked out and you need to press on it.
        if (lockOut)
        {
            //timed blinky
            float delta = Time.fixedTime - lockOutDisplayTimer;
            if (delta <= 5f) {
                bool blinky = (int)delta % 2 == 1;
                if (blinky && logoBlink) {
                    logoButton.color = Color.red;
                    logoBlink = false;
                } else if (!blinky && !logoBlink) {
                    logoButton.color = Color.white;
                    logoBlink = true;
                }
            //set it back to red.
            } else if (logoBlink) {
                logoButton.color = Color.red;
                logoBlink = false;
            }
        }
    }

    #endregion

    #region Helpers

    //Camera-based VRSL setups sometimes don't get the texture overridden
    void OnPreCull()
    {
        if (vrslCameraFix && state) {
            VRCGraphics.Blit(internalTexture, DMXTexture);
        }
    }

    void OnDisable()
    {
        if (state) {
            Debug.Log("[MIDIDMX] Session ended by object being disabled.");
            MidiEnd();
        }
    }

    //Enable/Disable
    void MidiStart() {
        knockState = 3;
        state = true;
        Debug.Log("[MIDIDMX] Unlocked and ready.");
        dataBlock = 0;
        ClearChannels();

        if (vrslReadback != null) {
            vrslReadback.SetProgramVariable("texture",internalTexture);
        }

        if (logoButton != null)
        {
            logoButton.color = Color.green;
        }
    }

    void MidiEnd() {
        state = false;
        knockState = 0;
        
        if (vrslReadback != null) {
            vrslReadback.SetProgramVariable("texture",readbackStoredTexture);
        }

        if (logoButton != null)
        {
            logoButton.color = Color.white;
        }
    }

    //util functions
    private string[] Add(string[] inputArray, string toAdd)
    {
        string[] output = new string[inputArray.Length + 1];
        Array.Copy(inputArray, output, inputArray.Length);
        output[inputArray.Length] = toAdd;

        return output;
    }

    private Component[] Add(Component[] inputArray, Component toAdd)
    {
        Component[] output = new Component[inputArray.Length + 1];
        Array.Copy(inputArray, output, inputArray.Length);
        output[inputArray.Length] = toAdd;

        return output;
    }

    #endregion
}

#if UNITY_EDITOR && !COMPILER_UDONSHARP
[CustomEditor(typeof(MIDIDMX))]
[CanEditMultipleObjects]
public class MIDIDMX_Editor : Editor
{
    SerializedProperty vrslReadback;
    SerializedProperty vrslControlPanel;
    SerializedProperty mode;
    SerializedProperty MIDIDMXRenderMat;
    SerializedProperty DMXTexture;

    int modeSaved = 0;

    void OnEnable()
    {
        vrslReadback = serializedObject.FindProperty("vrslReadback");
        vrslControlPanel = serializedObject.FindProperty("vrslControlPanel");
        mode = serializedObject.FindProperty("mode");
        MIDIDMXRenderMat = serializedObject.FindProperty("MIDIDMXRenderMat");
        DMXTexture = serializedObject.FindProperty("DMXTexture");
        modeSaved = mode.intValue;
    }

    public override void OnInspectorGUI()
    {
        if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;

        if (GUILayout.Button("Find Components"))
        {
            FindComponents();
        }

        if (mode.intValue != modeSaved) {
            modeSaved = mode.intValue;
            Material mat = (Material) MIDIDMXRenderMat.objectReferenceValue;
            mat.SetInt("_Mode", mode.intValue);
            EditorUtility.SetDirty(mat);
            Debug.Log("[MIDIDMX] Updated material");
        }

        DrawDefaultInspector();
    }

    void FindComponents() {
        //Find VRSL Readback
        {
            //we love reflection
            Type assembly = Type.GetType("VRSL.VRSL_GPUReadBack, Assembly-CSharp");

            if (assembly == null) {
                Debug.Log("[MIDIDMX] VRSL Readback not installed. Skipping.");
                vrslReadback.objectReferenceValue = null;
            } else {
                UnityEngine.Object component = FindObjectOfType(assembly);

                if (component == null) {
                    Debug.Log("[MIDIDMX] No VRSL Readback found in scene.");
                    vrslReadback.objectReferenceValue = null;
                } else {
                    Debug.Log("[MIDIDMX] Found VRSL Readback. Configuring MIDIDMX to swap it's texture.");
                    vrslReadback.objectReferenceValue = (UdonSharpBehaviour) component;
                }
            }
        }

        //MDMX
        {
            Type assembly = Type.GetType("MDMX.MDMXController, com.micksam7.mdmx");

            if (assembly == null) {
                Debug.Log("[MIDIDMX] MDMX not installed. Skipping.");
            } else {
                UnityEngine.Object component = FindObjectOfType(assembly);

                if (component == null) {
                    Debug.Log("[MIDIDMX] MDMX found but not used in this scene. Skipping.");
                } else {
                    Debug.Log("[MIDIDMX] Found MDMX. Configuring MIDIDMX to use it.");
                    UdonSharpBehaviour behaviour = (UdonSharpBehaviour) component;

                    if (behaviour.GetProgramVariable("gridVersion") != null && (int)behaviour.GetProgramVariable("gridVersion") >= 2) {
                        mode.intValue = (int)MIDIDMXMode.MDMX2;
                    } else {
                        mode.intValue = (int)MIDIDMXMode.MDMX;
                    }

                    DMXTexture.objectReferenceValue = (UnityEngine.Object) behaviour.GetProgramVariable("dmxInput");
                    behaviour.SetProgramVariable("mididmx",(MIDIDMX)target);
                }
            }
        }

        serializedObject.ApplyModifiedProperties();
    }
}
#endif
