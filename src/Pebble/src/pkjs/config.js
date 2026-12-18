// The settings page, built by Clay on the phone.

var settings = require('./settings');

var SettingKey = settings.SettingKey;
var UnitsSetting = settings.UnitsSetting;

module.exports = [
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
        description: 'For example, you.nocturne.run. When you save, the watch shows a code. ' +
          'Go to the address on the watch and enter the code to sign in.',
        attributes: {
          placeholder: 'you.nocturne.run',
          type: 'url',
          autocapitalize: 'off',
          autocorrect: 'off'
        }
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
