// The settings page, built by Clay on the phone.

var settings = require('./settings');

var SettingKey = settings.SettingKey;
var ItemId = settings.ItemId;
var UnitsSetting = settings.UnitsSetting;

var items = [
  {
    type: 'heading',
    defaultValue: 'Nocturne'
  },
  {
    type: 'section',
    items: [
      {
        type: 'input',
        messageKey: SettingKey.ServerUrl,
        label: 'Nocturne server',
        description: 'For example, you.nocturne.run. You approve the sign-in in your browser.',
        attributes: {
          placeholder: 'you.nocturne.run',
          // Not type `url`: that refuses to save an address without its scheme.
          type: 'text',
          inputmode: 'url',
          autocapitalize: 'off',
          autocorrect: 'off'
        }
      },
      {
        type: 'button',
        id: ItemId.SignInButton,
        defaultValue: 'Sign in'
      },
      {
        type: 'text',
        id: ItemId.SignInStatus,
        defaultValue: ''
      },
      {
        type: 'select',
        messageKey: SettingKey.Units,
        label: 'Glucose units',
        defaultValue: UnitsSetting.Server,
        options: [
          { label: 'Same as the server', value: UnitsSetting.Server },
          { label: 'mmol/L', value: UnitsSetting.Mmol },
          { label: 'mg/dL', value: UnitsSetting.MgDl }
        ]
      },
      {
        type: 'toggle',
        messageKey: SettingKey.ShowAlerts,
        label: 'Show alerts on the watch',
        description: 'The watch shows the warning and critical alerts of your Nocturne server, and ' +
          'vibrates. An alert can come late or not at all: the watch must be near your phone, the ' +
          'phone needs the internet, and this watchface must be on the watch. Keep the alarms of ' +
          'your phone and of your sensor app on.',
        defaultValue: false
      },
      {
        type: 'toggle',
        messageKey: SettingKey.ShareValues,
        label: 'Share values with other watchfaces',
        description: 'Other watchfaces can show your glucose, insulin and carbs. The Pebble app asks ' +
          'you about each one. Index, the assistant in the Pebble app, can read the values without a ' +
          'question, and can send them to the service that makes its answers. If you sign out or ' +
          'change the server, turn it on again.',
        defaultValue: false
      },
      {
        type: 'toggle',
        messageKey: SettingKey.SendHealth,
        label: 'Send steps and heart rate',
        description: 'Sends the steps and the heart rate that the watch records each minute to your ' +
          'Nocturne server, and to no other place. It starts with the last 7 days. It works while ' +
          'this watchface is on the watch. A watch without a heart rate sensor sends steps only. ' +
          'If you sign out or change the server, turn it on again.',
        defaultValue: false
      },
      {
        type: 'toggle',
        messageKey: SettingKey.SignOut,
        label: 'Sign out when I save',
        defaultValue: false
      }
    ]
  },
  {
    type: 'text',
    defaultValue: 'If you use Prelude on Android, it sends glucose and alerts to the watch. ' +
      'You do not need a server here for that.'
  },
  {
    type: 'submit',
    defaultValue: 'Save'
  }
];

// The toggles that need scopes of their own: { key, feature, name }, `name` as the settings page
// says it after "To".
var features = [
  {
    key: SettingKey.ShowAlerts,
    feature: settings.FEATURE_SETTINGS.ShowAlerts,
    name: 'show alerts'
  },
  {
    key: SettingKey.SendHealth,
    feature: settings.FEATURE_SETTINGS.SendHealth,
    name: 'send steps and heart rate'
  }
];

module.exports = { items: items, features: features };
